using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Export of a document to <c>.xlsx</c> (ClosedXML, MIT).
/// </summary>
/// <remarks>
/// Budget - 10 s p95, so the operation is background, with progress (tz/08 §8.2).
/// ⛔ EPPlus 5+ is forbidden by licence (noncommercial), so there is no
/// alternative here and none needs to be sought.
/// </remarks>
public sealed class ExcelExporter(
    ICellStore cellStore,
    IRowStore rowStore,
    IMetadataCache metadata,
    IStyleCatalog styles,
    IRegistryStore registries,
    StyleMapper styleMapper,
    FormulaTranslator formulaTranslator,
    IMethodologyStore? methodologies = null,
    ICalculationResultStore? results = null,
    IConditionalFormatStore? conditionalFormats = null,
    IDocumentHeaderStore? headers = null,
    IUiStringCatalog? catalog = null,

    // FR-0.2: version dependency graph (`cfg.FormulaDependency`) - formula ranges in the workbook
    // are expanded the way publication expanded them and the calculation computes them. Optional only for the sake of
    // tests that construct the exporter by hand; without it a range follows the workbook layout.
    ITemplateVersionStore? templateVersions = null,

    // CELL-STYLE L3b: user fill/text colour/bold of cells. Optional only for the sake of
    // tests that construct the exporter by hand; always resolved in the container.
    ICellStyleStore? cellStyles = null,

    // Permits PRMG: a group column prints "number - type" of member registry records. `null` - no groups.
    Ecr.Application.Permits.Groups.ILookupTargetResolver? groups = null,

    // RS: group names and sheet copies of the document - one workbook sheet per original and per copy ("<Name> N").
    // Optional only for the sake of tests that construct the exporter by hand; without it copies are not named.
    IDocumentSheetCopyStore? sheetCopies = null,

    // ✎ P6b (§10.4): a period with an archive snapshot marker - the `Calculated` column comes from the SNAPSHOT, not from live bindings.
    Ecr.Application.Ports.IArchivedCalculationSnapshot? archivedCalculations = null,

    // ⛔ S-2 (audit 17.12): the period must be in the document's project BEFORE instances are created - the task can be repeated with
    // any key. Optional only for the sake of tests that construct the exporter by hand.
    IPeriodStore? periods = null,

    // Which columns are kept in the rows of another period: their values are noted in the map. `null` - none.
    IMonthColumnRouter? monthRouter = null,

    // What the page says about its numbers. `null` (tests that construct the exporter by hand) - only the numbers typed over a formula.
    Ecr.Application.Documents.ExportMarksReader? marks = null,

    // F337: tables of source events, whose rows stand in every month. `null` (tests that construct the exporter by hand) - none.
    IMonthlyEventTables? eventTables = null) : IExcelExporter
{
    /// <summary>Row where the first block of a sheet starts.</summary>
    private const int FirstRow = 1;

    /// <summary>How many empty rows between tables of one sheet.</summary>
    private const int GapRows = 2;

    /// <summary>Maximum sheet name length in Excel.</summary>
    private const int MaxSheetNameLength = 31;

    /// <summary>Characters forbidden in a sheet name.</summary>
    private static readonly char[] ForbiddenInSheetName = ['[', ']', ':', '*', '?', '/', '\\'];

    /// <summary>Workbook map settings; shared across all calls.</summary>
    private static readonly JsonSerializerOptions MapOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Empty row list - for a table that has none.</summary>
    private static readonly IReadOnlyDictionary<string, long> NoRows =
        new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>Empty row version list - for a table without rows (D1-02).</summary>
    private static readonly IReadOnlyDictionary<string, string> NoVersions =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Empty slice - for a table that has no non-empty cells.</summary>
    private static readonly IReadOnlyList<CellRecord> NoCells = [];

    /// <inheritdoc />
    public async Task<Stream> ExportAsync(long documentId, ExcelExportOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        var periodKey = new PeriodKey(options.PeriodKey);

        // ⛔ S-2 (audit 17.12, CNT-4): the period is not in the document's project - refuse BEFORE `EnsureTableInstancesAsync`.
        await Ecr.Application.Documents.DocumentPeriodGuard.RequireAsync(periods, documentId, options.PeriodKey, ct).ConfigureAwait(false);

        // ⛔ Table instances are created on the FIRST opening of a document
        // (`GetDocumentTablesHandler`, `A7-30`). A document that was created and not yet
        // opened has none, and export refused with "the document does not exist or is
        // empty" - although the document exists and the template gives it tables (UX pass
        // 2026-09-24, live stand). The call is idempotent.
        await rowStore.EnsureTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);

        var instances = await rowStore
            .GetTableInstancesAsync(documentId, periodKey, ct)
            .ConfigureAwait(false);

        if (instances.Count == 0)
        {
            throw new NotFoundException(
                "ECR-DOC-0404",
                $"Document {documentId} for period {options.PeriodKey} does not exist or is empty.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.periodEmpty",
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["periodKey"] = options.PeriodKey.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var snapshot = await metadata
            .GetAsync(instances[0].TemplateVersionId, ct)
            .ConfigureAwait(false);

        var styleMap = options.IncludeStyles
            ? await styles.GetAsync(snapshot.TemplateVersionId, ct).ConfigureAwait(false)
            : new Dictionary<int, StyleDef>();

        var lookups = await LookupsAsync(snapshot, ct).ConfigureAwait(false);

        // FR-2.6/2.7: conditional formatting - the same rules and the same function
        // (`ConditionalFormatEvaluator`) as in the grid; it is style, so only with styles.
        var formatRules = options.IncludeStyles && conditionalFormats is not null
            ? Ecr.Application.Templates.ConditionalFormatEvaluator.ByColumn(
                await conditionalFormats.GetAsync(snapshot.TemplateVersionId, ct).ConfigureAwait(false))
            : new Dictionary<string, IReadOnlyList<ConditionalFormatRule>>();

        // ⛔ S6 (FR-6.6): tables forbidden to the person who ordered the export do
        // not get into the workbook at all - neither as a sheet, nor as a map block, nor as
        // values. They are removed BEFORE reading, so the batch queries below do not
        // take them either. `null` - a task from before S6, see `ExcelExportOptions`.
        var hiddenTables = options.HiddenTableDefIds?.ToHashSet() ?? [];
        instances = [.. instances.Where(i => !hiddenTables.Contains(i.TableDefId))];

        // ⛔ RS: an instance is by (table, copy), not by table: a sheet copy has its OWN instances of the same tables.
        // Key `0` is the original. One workbook sheet per original and per copy, the workbook map key is the instance Id
        // (reverse import routes by it, so a copy does not merge with the original).
        var byTableCopy = instances.ToDictionary(i => (i.TableDefId, CopyKey: i.SheetCopyId ?? 0));
        var groupOf = sheetCopies is null
            ? new Dictionary<int, SheetCopyGroupInfo>()
            : (await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false))
                .ToDictionary(g => g.SheetDefId);

        // ⛔ Rows and cells of ALL tables are read with TWO batch queries
        // before the loop, not two queries per each of the ~90 tables of the document
        // (directive №14 §3.6). Batch methods for this already exist in the ports - they were added by Q-165/Q-168
        // following the same defect in the import preview;
        // export remained the only place that did not use them.
        //
        // ⚠ One period for the whole set: `GetTableInstancesAsync` above already
        // selected instances precisely by `periodKey`, so `instance.PeriodKey`
        // of each equals it - a separate key per table would be the same
        // number presented as different.
        var instanceIds = instances.Select(i => i.TableInstanceId).ToList();

        var rowIdsBatch = await rowStore
            .GetRowIdsBatchAsync(instanceIds, periodKey, ct)
            .ConfigureAwait(false);

        // ⛔ D1-02 (HU-13 Q1, option A). Row versions go into the workbook map, so that
        // import can tell "a person changed it in the workbook" from "someone changed it in the database
        // after export". Without them old workbook values silently came back
        // over other people's later edits.
        //
        // ⚠ Versions are read BEFORE values. A write between the two reads then gives a
        // version OLDER than the exported values, and import will see a redundant
        // conflict (the safe side). The reverse order would give a version newer
        // than the value in the workbook - exactly the silent loss this closes.
        var versionsBatch = await rowStore
            .GetRowVersionsBatchAsync(instanceIds, periodKey, ct)
            .ConfigureAwait(false);

        var slicesBatch = await cellStore
            .ReadSlicesAsync(instanceIds, periodKey, ct)
            .ConfigureAwait(false);

        // R4: the workbook has the rows of the grid.
        var content = await Ecr.Application.Security.LateRows
            .ContentAsync(rowStore, Ecr.Application.Security.LateRowsOf.Page, periodKey, rowIdsBatch, slicesBatch, ct, snapshot)
            .ConfigureAwait(false);
        (rowIdsBatch, slicesBatch) = (content.RowIds, content.Cells);
        var stored = new Ecr.Application.Documents.ExportContent(documentId, periodKey, snapshot, instances, rowIdsBatch, slicesBatch)
        {
            HiddenColumns = options.HiddenColumnDefIds ?? [], TellsOutOfDate = options.TellsOutOfDate, Language = options.Language,
        };
        var found = marks is null
            ? new Ecr.Application.Documents.ExportMarks { Typed = Ecr.Application.Documents.ExportMarksReader.TypedOverFormula(stored) }
            : await marks.ReadAsync(stored, ct).ConfigureAwait(false);
        var approvedWithout = (options.NamedMonths ?? Ecr.Application.Security.NamedMonths.None).Of(content.Late);
        var lateColumnNote = approvedWithout.Count == 0
            ? string.Empty
            : await LateColumnNoteAsync(options.Language, ct).ConfigureAwait(false);

        // CELL-STYLE L3b: user formatting is style, so only with styles; ONE batch query per document.
        // Lies between the column style and conditional formatting (as a layer in the grid); reverse import ignores it.
        var userStyles = options.IncludeStyles && cellStyles is not null
            ? await cellStyles.ReadInstancesAsync(instanceIds, periodKey, ct).ConfigureAwait(false)
            : new Dictionary<long, IReadOnlyList<Ecr.Domain.Entities.Documents.CellStyle>>();

        // ⛔ F-02 (fourth UX round): the `Calculated` column is the
        // methodology number, resolved by the same reference resolution as the grid
        // (`ShownResults`: the month that owns the column, calculation rows too). Before that the workbook gave it out empty.
        // ⚠ The ports are optional only for the sake of tests that construct the exporter
        // by hand; always resolved in the container.
        if (methodologies is not null && results is not null)
        {
            slicesBatch = await new Ecr.Application.Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations)
                .ApplyAsync(documentId, options.PeriodKey, snapshot, instances, rowIdsBatch, slicesBatch, ct)
                .ConfigureAwait(false);
        }

        // A cell nobody filled holds the default the grid shows; the import knows it is not a person's value (`ImportDiffBuilder`).
        slicesBatch = (await new Ecr.Application.Recalculation.ColumnDefaultValues(metadata, registries)
                .ForSnapshotAsync(snapshot, ct).ConfigureAwait(false))
            .Complete(slicesBatch, instances, rowIdsBatch, periodKey);

        // After the slices: they have already made the router read the document and the calendar of the year.
        var otherPeriod = await OtherPeriodColumns.ByTableAsync(
                monthRouter, documentId, periodKey, snapshot.Sheets.SelectMany(s => s.Tables), ct)
            .ConfigureAwait(false);

        // F337: the table of the period stays where it is and is imported back; the other months stand on a sheet of their own.
        var (eventIds, eventMonths) = await new Ecr.Application.Documents.EventMonthsExport(
                eventTables, metadata, rowStore, cellStore, registries,
                methodologies is not null && results is not null
                    ? new Ecr.Application.Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations)
                    : null,
                marks)
            .ReadAsync(
                new Ecr.Application.Documents.EventMonthsRequest(
                    documentId, options.PeriodKey, snapshot, hiddenTables, options.HiddenColumnDefIds ?? [],
                    options.NamedMonths ?? Ecr.Application.Security.NamedMonths.None, options.TellsOutOfDate, options.Language),
                ct).ConfigureAwait(false);

        using var workbook = new XLWorkbook();

        // Carrier of individual style values: ClosedXML does not let you create an `IXLStyle`
        // outside a workbook (`XLStyle` is internal), and a style taken from the workbook itself
        // (`worksheet.Style`) is a LIVE proxy to its default style, and
        // editing such a "sample" silently repaints the whole sheet. So the samples
        // live in a separate workbook that nobody saves.
        using var styleSource = new StyleSource();

        var blocks = new List<ExcelTableBlock>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sheet in snapshot.Sheets.Where(s => !s.IsDeleted).OrderBy(s => s.Ordinal))
        {
            groupOf.TryGetValue(sheet.Id, out var group);

            // Original first, then copies by number (`0` is the original).
            var copyKeys = Enumerable.Repeat(0L, 1)
                .Concat(sheet.Tables
                    .Where(t => !t.IsDeleted)
                    .SelectMany(t => instances.Where(i => i.TableDefId == t.Id && i.SheetCopyId is not null))
                    .Select(i => i.SheetCopyId!.Value)
                    .Distinct()
                    .OrderBy(id => group?.Copies.FirstOrDefault(c => c.SheetCopyId == id)?.Ordinal ?? short.MaxValue)
                    .ThenBy(id => id));

            foreach (var copyKey in copyKeys)
            {
                var tables = sheet.Tables
                    .Where(t => !t.IsDeleted && byTableCopy.ContainsKey((t.Id, copyKey)))
                    .OrderBy(t => t.Ordinal)
                    .ToList();

                if (tables.Count == 0)
                {
                    continue;
                }

                var name = SheetName(sheet, group, copyKey, options.Language, usedNames);
                var worksheet = workbook.Worksheets.Add(name);
                var row = FirstRow;
                var headerRows = new List<int>(tables.Count);
                var lastColumn = 0;
                var contentLength = new List<int>();

                foreach (var table in tables)
                {
                    var instance = byTableCopy[(table.Id, copyKey)];

                    var block = WriteTable(
                        worksheet, name, table, instance, snapshot, styleMap, lookups, styleSource, options, row,
                        rowIdsBatch.GetValueOrDefault(instance.TableInstanceId, NoRows),
                        versionsBatch.GetValueOrDefault(instance.TableInstanceId, NoVersions),
                        slicesBatch.GetValueOrDefault(instance.TableInstanceId, NoCells),
                        formatRules,
                        contentLength,
                        OtherPeriodColumns.Of(otherPeriod, table.Id, instance.SheetCopyId),
                        userStyles.GetValueOrDefault(instance.TableInstanceId));

                    if (eventIds.Contains(table.Id) && instance.SheetCopyId is null)
                    {
                        NameMonth(worksheet.Cell(row, 1), options.PeriodKey);
                    }

                    foreach (var column in block.Columns)
                    {
                        if (approvedWithout.TryGetValue((instance.TableInstanceId, column.ColumnDefId), out var months))
                        {
                            NoteLateColumn(worksheet.Cell(block.HeaderRow, column.Number), lateColumnNote, months, options.PeriodKind);
                        }
                    }

                    blocks.Add(block with { SheetCopyId = instance.SheetCopyId });
                    headerRows.Add(block.HeaderRow);

                    // +1 - the row label column right of the data columns.
                    lastColumn = Math.Max(lastColumn, block.Columns.Count + 1);
                    row = block.HeaderRow + block.Rows.Count + 1 + GapRows;
                }

                AdjustHeaders(worksheet, headerRows, lastColumn, contentLength);

                // ⚠ The HEADER row of the first table is frozen, not the first
                // row of the sheet: the first holds the table name, and freezing at
                // it would leave the name visible rather than the column labels - i.e. exactly
                // what freezing is done for.
                var firstHeader = blocks.FirstOrDefault(b => b.SheetName == name)?.HeaderRow ?? FirstRow;
                worksheet.SheetView.FreezeRows(firstHeader);
            }
        }

        if (options.IncludeFormulas)
        {
            IReadOnlyList<FormulaDependency> graph = templateVersions is null
                ? []
                : await templateVersions
                    .ListFormulaDependenciesAsync(snapshot.TemplateVersionId, ct)
                    .ConfigureAwait(false);

            WriteFormulas(workbook, snapshot, blocks, graph, found.Typed);
        }

        ExportNotes.Write(workbook, blocks, found);
        await WriteEventMonthsAsync(workbook, snapshot, eventMonths, lookups, styleSource, options, usedNames, ct).ConfigureAwait(false);

        // A2-12 / ✎ D-477 (audit 2026-11 X-2): header fields - a separate VISIBLE sheet, as the FIRST and active tab
        // (like "2. Contract" in Land). Written AFTER the data sheets (their names take priority in `usedNames`: the data
        // sheet "Document header" stays itself), and moved to position 1 in `WriteHeaderSheetAsync`. Not as a block
        // at the top of a data sheet: that would shift table rows, and with them the workbook map, the frozen row and the columns
        // of reverse import. Import neither reads nor scans a sheet outside the map (`StrayValueDetector` walks only
        // the sheets of map blocks), and finds map sheets by NAME (`ExcelImporter`), so the position does not affect import.
        await WriteHeaderSheetAsync(workbook, snapshot, documentId, options, usedNames, ct).ConfigureAwait(false);

        // ⚠ Import P3: fingerprints of calculated cells - AFTER formulas, i.e.
        // exactly what the person gets in the workbook. By them import tells
        // "a calculated cell was changed" from "the workbook went stale after recalculation".
        WriteMap(workbook, new ExcelWorkbookMap(
            documentId, options.PeriodKey, snapshot.TemplateVersionId, Fingerprinted(workbook, blocks)));

        // ⚠ A Stream is returned, not bytes: a 500×60×12 document in memory is
        // tens of MB per parallel export, and exactly these bring the process down
        // on the last day of the period, when everyone exports at once.
        //
        // ⛔ And that is exactly why this is a FILE, not a `MemoryStream`. Before directive №14 §3.6
        // the comment above already promised a "stream", and the code beside it did exactly what the
        // comment warned against: held the full workbook content in memory as a SECOND
        // copy - next to the ClosedXML object model, which already weighs
        // hundreds of megabytes on a 91 × 500 × 60 document.
        //
        // ⚠ `DeleteOnClose`: the file disappears as soon as the consumer closes the stream
        // (`ExcelExportJob` takes it via `await using`). Scheduled cleanup
        // is not needed - there is nothing to write and nothing to forget.
        var output = TemporaryFile();

        try
        {
            workbook.SaveAs(output);
            output.Position = 0;
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return output;
    }

    /// <summary>The month a table of source events is written for, next to its name.</summary>
    private static void NameMonth(IXLCell title, int periodKey)
        => WriteText(title, $"{title.GetString()} - {Ecr.Application.Documents.HeaderSheetLayout.PeriodLabel(periodKey, null)}");

    /// <summary>
    /// F337: all months of the tables of source events, one under another, each with its month in the name. The sheet is not in the map: the
    /// import reads the table of the period on its own sheet and does not look here, and the first line says so.
    /// </summary>
    private async Task WriteEventMonthsAsync(
        XLWorkbook workbook, TemplateVersionSnapshot snapshot, IReadOnlyList<Ecr.Application.Documents.EventTableMonthContent> months,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups, StyleSource styleSource, ExcelExportOptions options,
        HashSet<string> usedNames, CancellationToken ct)
    {
        if (months.Count == 0)
        {
            return;
        }

        var labels = await Ecr.Application.Documents.EventMonthsLabels.ResolveAsync(catalog, options.Language, ct).ConfigureAwait(false);
        var worksheet = workbook.Worksheets.Add(
            UniqueName(CleanSheetName(labels.Sheet, Ecr.Application.Documents.EventMonthsLabels.Default.Sheet), usedNames));
        WriteText(worksheet.Cell(FirstRow, 1), labels.Note);
        worksheet.Cell(FirstRow, 1).Style.Font.Italic = true;

        var row = FirstRow + GapRows;
        var headerRows = new List<int>(months.Count);
        var contentLength = new List<int>();
        var lastColumn = 0;
        var parts = new Dictionary<int, (IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> Lookups, IReadOnlyDictionary<int, StyleDef> Styles)>();
        var order = snapshot.Sheets.OrderBy(s => s.Ordinal).SelectMany(s => s.Tables.OrderBy(t => t.Ordinal)).Select(t => t.Id).ToList();
        foreach (var month in months.OrderBy(m => order.IndexOf(m.TableDefId)).ThenBy(m => m.PeriodKey))
        {
            var version = month.Snapshot.TemplateVersionId;
            if (!parts.TryGetValue(version, out var part))
            {
                part = (
                    version == snapshot.TemplateVersionId ? lookups : await LookupsAsync(month.Snapshot, ct).ConfigureAwait(false),
                    options.IncludeStyles ? await styles.GetAsync(version, ct).ConfigureAwait(false) : new Dictionary<int, StyleDef>());
                parts[version] = part;
            }

            var block = WriteTable(
                worksheet, worksheet.Name, month.Table, month.Instance, month.Snapshot, part.Styles, part.Lookups, styleSource,
                options with { HiddenColumnDefIds = [.. month.HiddenColumns] }, row, month.RowIds, NoVersions, month.Cells,
                new Dictionary<string, IReadOnlyList<ConditionalFormatRule>>(), contentLength, new HashSet<int>());
            NameMonth(worksheet.Cell(row, 1), month.PeriodKey);
            ExportNotes.Write(workbook, [block], month.Marks);
            headerRows.Add(block.HeaderRow);
            lastColumn = Math.Max(lastColumn, block.Columns.Count + 1);
            row = block.HeaderRow + block.Rows.Count + 1 + GapRows;
        }

        AdjustHeaders(worksheet, headerRows, lastColumn, contentLength);
    }

    /// <summary>
    /// Header sheet as the "2. Contract" form of Land (audit 2026-11 X-5, D-477): columns "label | value", the field code in
    /// hidden column C; order and labels as on the document card (<see cref="Ecr.Application.Documents.HeaderSheetLayout"/>).
    /// First and active tab of the workbook (X-2). If the template has no header fields, there is no sheet.
    /// </summary>
    /// <remarks>
    /// X-4: service rows File Number / Version (from <see cref="ExcelExportOptions"/>; no value - no row) and
    /// "Reporting period" (always, last) - the second argument of <see cref="Ecr.Application.Documents.HeaderSheetLayout.Order"/>.
    /// </remarks>
    private async Task WriteHeaderSheetAsync(
        XLWorkbook workbook, TemplateVersionSnapshot snapshot, long documentId, ExcelExportOptions options,
        HashSet<string> usedNames, CancellationToken ct)
    {
        var fields = await Ecr.Application.Documents.DocumentHeaderExport
            .ReadAsync(headers, registries, snapshot, documentId, options.Language, ct, groups, contractLayout: true)
            .ConfigureAwait(false);

        if (fields.Count == 0)
        {
            return;
        }

        var labels = await Ecr.Application.Documents.HeaderExportLabels
            .ResolveAsync(catalog, options.Language, ct).ConfigureAwait(false);

        var rows = Ecr.Application.Documents.HeaderSheetLayout.Order(fields, ServiceRows(options, labels));

        var fallbackName = Ecr.Application.Documents.HeaderExportLabels.Fallback.Sheet;
        var sheet = workbook.Worksheets.Add(UniqueName(CleanSheetName(labels.Sheet, fallbackName), usedNames));

        // ✎ D-477 (X-2): the first tab, the only selected and active one - Excel opens the workbook on the header. Other tabs are explicitly
        // deselected: Excel opens two selected tabs as a group ("[Group]"), and an edit of one would land in both.
        sheet.Position = 1;
        foreach (var other in workbook.Worksheets)
        {
            other.TabSelected = false;
        }

        sheet.TabSelected = true;
        sheet.SetTabActive();

        // X-6: all text goes through WriteText, otherwise ClosedXML drops the leading apostrophe.
        WriteText(sheet.Cell(1, 1), labels.Field);
        WriteText(sheet.Cell(1, 2), labels.Value);
        WriteText(sheet.Cell(1, 3), labels.Code);
        sheet.Range(1, 1, 1, 3).Style.Font.Bold = true;

        var labelWidth = labels.Field.Length;
        var valueWidth = labels.Value.Length;

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var number = i + 2;

            WriteText(sheet.Cell(number, 1), row.Label);
            WriteText(sheet.Cell(number, 3), row.Code);

            var cell = sheet.Cell(number, 2);
            switch (row.Value)
            {
                case decimal numeric:
                    cell.Value = numeric;
                    break;
                case bool flag:
                    cell.Value = flag;
                    break;
                case DateTime date:
                    cell.Value = date;
                    cell.Style.DateFormat.Format = date.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
                    break;
                case string text:
                    WriteText(cell, text);
                    break;
            }

            labelWidth = Math.Max(labelWidth, row.Label.Length);

            // X-3: width follows what is visible (the list record name), not the code in Text.
            valueWidth = Math.Max(valueWidth, (row.Value as string)?.Length ?? row.Text?.Length ?? 0);
        }

        sheet.Column(1).Width = Math.Min(labelWidth + ContentPadding, MaxHeaderLabelWidth);

        // ✎ F13 acceptance (P3, L24): the value column is no narrower than MinHeaderValueWidth - short values gave a width of
        // 7.7, and a value typed by a person into the workbook could not be read.
        sheet.Column(2).Width = Math.Clamp(valueWidth + ContentPadding, MinHeaderValueWidth, MaxHeaderValueWidth);
        sheet.Column(1).Style.Alignment.WrapText = true;
        sheet.Column(2).Style.Alignment.WrapText = true;
        sheet.Column(3).Hide();
        sheet.SheetView.FreezeRows(1);
        sheet.PageSetup.FitToPages(1, 0);
    }

    /// <summary>X-5: maximum width of the header sheet label column, in characters (beyond that - wrap).</summary>
    private const double MaxHeaderLabelWidth = 60;

    /// <summary>X-5: maximum width of the header sheet value column, in characters (beyond that - wrap, not truncation).</summary>
    private const double MaxHeaderValueWidth = 80;

    /// <summary>F13 acceptance (P3): minimum width of the header sheet value column, in characters.</summary>
    private const double MinHeaderValueWidth = 30;

    /// <summary>
    /// X-4 (PO decision 11.11): service rows of the Contract form - File Number and Version (the same labels as on the
    /// document card) - and the export reporting period. The order on the sheet is set by <see cref="Ecr.Application.Documents.HeaderSheetLayout.Order"/>.
    /// </summary>
    private static List<Ecr.Application.Documents.HeaderExportRow> ServiceRows(
        ExcelExportOptions options, Ecr.Application.Documents.HeaderExportLabels labels)
    {
        var rows = new List<Ecr.Application.Documents.HeaderExportRow>(3);
        if (!string.IsNullOrWhiteSpace(options.DocumentBusinessKey))
        {
            rows.Add(new(
                "FileNumber", labels.FileNumber, options.DocumentBusinessKey, options.DocumentBusinessKey, false, "fileNumber"));
        }

        if (!string.IsNullOrWhiteSpace(options.TemplateVersionLabel))
        {
            rows.Add(new(
                "Version", labels.Version, options.TemplateVersionLabel, options.TemplateVersionLabel, false, "version"));
        }

        var period = Ecr.Application.Documents.HeaderSheetLayout.PeriodLabel(options.PeriodKey, options.PeriodKind);
        rows.Add(new("Period", labels.Period, period, period, false));
        return rows;
    }

    /// <summary>Empty file that deletes itself when the stream is closed.</summary>
    private static FileStream TemporaryFile()
        => new(
            Path.Combine(Path.GetTempPath(), $"ecr-export-{Guid.NewGuid():N}.xlsx"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 64 * 1024,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);

    /// <summary>
    /// Fits column widths to the HEADER ROWS, not to the whole sheet.
    /// </summary>
    /// <remarks>
    /// ⛔ Before directive №14 §3.6 this held <c>Columns().AdjustToContents()</c>
    /// over the whole sheet: ClosedXML measures the TEXT width of every cell, i.e.
    /// at 500 × 60 that is thirty thousand font measurements per table (measured:
    /// 482 ms versus 5 ms on a header row).
    ///
    /// ⚠ This is a VISIBLE change, and it is more honest to name it than to stay silent: a column with
    /// long values no longer widens for them. Column labels
    /// are fully visible, a long value is cut off, as in any workbook where
    /// the width was not touched.
    ///
    /// ⚠ A sheet carries several tables with DIFFERENT headers, and
    /// <c>AdjustToContents</c> accepts one row range and every call
    /// OVERWRITES the width. So the maximum over header rows is taken here
    /// manually - otherwise the last table of the sheet would truncate the headers of all
    /// previous ones.
    /// </remarks>
    private static void AdjustHeaders(
        IXLWorksheet worksheet, List<int> headerRows, int lastColumn, List<int> contentLength)
    {
        if (headerRows.Count == 0 || lastColumn == 0)
        {
            return;
        }

        var widths = new double[lastColumn + 1];

        foreach (var header in headerRows)
        {
            worksheet.Columns(1, lastColumn).AdjustToContents(header, header);

            for (var number = 1; number <= lastColumn; number++)
            {
                widths[number] = Math.Max(widths[number], worksheet.Column(number).Width);
            }
        }

        // T4-04: width also fits the CONTENT (lengths collected while writing values, without
        // font measuring - that was the expensive part), within [header; MaxContentWidth].
        for (var number = 1; number <= lastColumn; number++)
        {
            var content = number < contentLength.Count
                ? Math.Min(contentLength[number] + ContentPadding, MaxContentWidth)
                : 0;

            worksheet.Column(number).Width = Math.Max(widths[number], content);
        }
    }

    /// <summary>Upper bound of the column width by content, in characters.</summary>
    private const double MaxContentWidth = 50;

    /// <summary>Allowance for indents and digit separators, in characters.</summary>
    private const int ContentPadding = 2;

    /// <summary>Allowance for number formatting (<c>0.000</c>, digit separators).</summary>
    private const int NumberFormatPadding = 4;

    /// <summary>Label of the row-label column - in the export language.</summary>
    private static string RowLabelHeader(string language) => language switch
    {
        "ru" => "Строка",
        "kz" or "kk" => "Жол",
        _ => "Row",
    };

    /// <summary>Approximate display length of a value, in characters.</summary>
    private static int DisplayLength(CellValueData value, ColumnDef column)
    {
        if (value.ValueNumeric is { } number)
        {
            var length = number.ToString(CultureInfo.InvariantCulture).Length;

            // ✎ 2026-12-23: the column format pads zeros up to Scale ("0.00#############"; 12 at scale 6 shows "12.000000") and,
            // unlike "General", a fixed format does not shorten itself: a column narrower than the text shows ######.
            // The text is the number's own digits, or the integer part plus the padded places - whichever is longer.
            if (string.IsNullOrWhiteSpace(column.DisplayFormat) && column.Scale is { } scale and >= 1 and <= StyleMapper.MaxPaddedScale)
            {
                var integerDigits = Math.Max(1, Math.Truncate(Math.Abs(number)).ToString(CultureInfo.InvariantCulture).Length);
                length = Math.Max(length, integerDigits + 1 + scale);
            }

            return length + NumberFormatPadding;
        }

        if (value.ValueString is { } text)
        {
            return text.Length;
        }

        return value.ValueDate is not null ? 10 : 8;
    }

    /// <summary>The text the grid shows for a column that was added after an approval, in the language of the workbook.</summary>
    private async Task<string> LateColumnNoteAsync(string? language, CancellationToken ct)
    {
        const string key = "grid.columnAfterApprovalHint";
        const string fallback =
            "These months were approved before this column was added: {months}. The column is empty there and does not change what was approved; "
            + "the other months use it. To use it in one of these months, return that month to work.";
        var strings = catalog is null
            ? null
            : (await catalog.GetAsync(string.IsNullOrWhiteSpace(language) ? "en" : language, ct).ConfigureAwait(false)).Strings;
        return strings is not null && strings.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) && text != key ? text : fallback;
    }

    /// <summary>A comment on the header of the column: the cells stay as they are, for reverse import too.</summary>
    private static void NoteLateColumn(IXLCell header, string note, IReadOnlyList<int> months, string? periodKind)
    {
        var comment = header.CreateComment();

        // Otherwise the account the service runs under.
        comment.Author = "ECR";
        comment.AddText(note.Replace(
            "{months}",
            string.Join(", ", months.Select(m => Ecr.Application.Documents.HeaderSheetLayout.PeriodLabel(m, periodKind))),
            StringComparison.Ordinal));
    }

    /// <summary>Writes one table and returns its block in the workbook map.</summary>
    /// <remarks>
    /// ⚠ The method is SYNCHRONOUS and takes rows with cells ready-made. Before directive
    /// №14 §3.6 it went to the database twice itself - and did so for each of the ~90 tables
    /// of the document.
    /// </remarks>
    private ExcelTableBlock WriteTable(
        IXLWorksheet worksheet,
        string sheetName,
        TableDef table,
        TableInstanceRef instance,
        TemplateVersionSnapshot snapshot,
        IReadOnlyDictionary<int, StyleDef> styleMap,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups,
        StyleSource styleSource,
        ExcelExportOptions options,
        int startRow,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlyDictionary<string, string> rowVersions,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, IReadOnlyList<ConditionalFormatRule>> formatRules,
        List<int> contentLength,
        IReadOnlySet<int> otherPeriod,
        IReadOnlyList<Ecr.Domain.Entities.Documents.CellStyle>? userStyles = null)
    {
        // ⛔ S6: a forbidden column is treated like a hidden one: no header, no values.
        // A formula referring to it is not translated (`#REF!` →
        // `FormulaTranslator.IsBroken`) and stays a value.
        var columns = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden
                        && options.HiddenColumnDefIds?.Contains(c.Id) != true)
            .OrderBy(c => c.Ordinal)
            .ToList();

        var titleRow = startRow;
        worksheet.Cell(titleRow, 1).Value = table.NameL10n.Get(options.Language) ?? table.Code;
        worksheet.Cell(titleRow, 1).Style.Font.Bold = true;

        // Column header groups: group rows lie between the table name and the column label row;
        // the label row stays the LAST header row (HeaderRow). Without groups - exactly as before.
        var groupPaths = HeaderGroupPaths(table, columns);
        var groupRows = groupPaths.Count == 0 ? 0 : groupPaths.Max(p => p.Count);
        var headerRow = titleRow + 1 + groupRows;
        var columnRefs = new List<ExcelColumnRef>(columns.Count);
        var columnNumbers = new Dictionary<int, int>(columns.Count);

        // The header style is one for the whole table (both its parts,
        // `MarkHeader` and `HeaderStyleId`, belong to the TABLE, not a column), so it is
        // built once and applied to the whole header row in one assignment.
        var headerStyleValue = styleSource.Fresh();
        styleMapper.MarkHeader(headerStyleValue);

        if (options.IncludeStyles && table.HeaderStyleId is { } headerStyle)
        {
            styleMapper.Apply(headerStyleValue, styleMap.GetValueOrDefault(headerStyle));
        }

        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];

            worksheet.Cell(headerRow, i + 1).Value =
                column.HeaderL10n.Get(options.Language) ?? column.Code;

            columnNumbers[column.Id] = i + 1;

            columnRefs.Add(new ExcelColumnRef(
                column.Id,
                column.Code,
                i + 1,
                IsCalculated(column),
                column.LookupRegistryDefId)
            {
                OtherPeriod = otherPeriod.Contains(column.Id) ? true : null,
            });
        }

        if (columns.Count > 0)
        {
            worksheet.Range(headerRow, 1, headerRow, columns.Count).Style = headerStyleValue;
        }

        if (groupRows > 0)
        {
            WriteGroupRows(worksheet, groupPaths, groupRows, titleRow + 1, headerStyleValue, options.Language, contentLength);
        }

        // Row order follows the template description, and rows without a description go in the order of
        // appearance (row identifier). An order "as it came from the database" would change
        // from run to run, and a diff of two exports would show changes where
        // there are none.
        //
        // ⛔ `V-10`: this is the SAME rule as in the grid (`GetTableSliceHandler`:
        // `Ordinal`, then `RowId`). Before that, rows without a description went by key
        // ORDINALLY - `R1, R10, …, R18, R2` - and the workbook did not match the screen it
        // was exported from.
        var keys = rowIds.Keys
            .OrderBy(k => snapshot.RowsByKey.TryGetValue((table.Id, k), out var def) ? def.Ordinal : int.MaxValue)
            .ThenBy(k => rowIds[k])
            .ToList();

        // The map does not carry the versions of the other periods' rows, so their values are noted instead.
        var storedByRow = otherPeriod.Count == 0
            ? null
            : cells.Where(c => otherPeriod.Contains(c.Address.ColumnDefId)).ToLookup(c => c.Address.TableRowId);

        var rowRefs = new List<ExcelRowRef>(keys.Count);
        var rowNumbers = new Dictionary<string, int>(keys.Count, StringComparer.Ordinal);

        for (var r = 0; r < keys.Count; r++)
        {
            var number = headerRow + 1 + r;
            rowRefs.Add(new ExcelRowRef(keys[r], number)
            {
                Version = rowVersions.GetValueOrDefault(keys[r]),
                Stored = storedByRow is null
                    ? null
                    : StoredValueFingerprint.OfRow(
                        columnRefs, storedByRow[rowIds[keys[r]]].ToDictionary(c => c.Address.ColumnDefId, c => c.Value)),
            });
            rowNumbers[keys[r]] = number;
        }

        StyleDataColumns(worksheet, columns, styleMap, styleSource, options, headerRow, keys.Count);
        WriteValues(worksheet, cells, rowIds, columns, columnNumbers, rowNumbers, lookups, contentLength);

        // T4-04: row labels go in the column RIGHT of the data columns. The numbers of
        // data columns (and with them the map and import) stay the same.
        var labelColumn = columns.Count + 1;
        worksheet.Cell(headerRow, labelColumn).Value = RowLabelHeader(options.Language);
        worksheet.Cell(headerRow, labelColumn).Style = headerStyleValue;

        foreach (var key in keys)
        {
            var label = snapshot.RowsByKey.TryGetValue((table.Id, key), out var rowDef)
                ? rowDef.LabelL10n.Get(options.Language)
                : null;

            var text = string.IsNullOrWhiteSpace(label) ? key : label;
            worksheet.Cell(rowNumbers[key], labelColumn).Value = text;
            Widen(contentLength, labelColumn, text.Length);
        }

        // D-393: layer order - column < ROW < user < conditional format. The template row style
        // (`RowDef.StyleId`, as `RowDto.Style` in the slice) - after the column style, before the user colour.
        if (options.IncludeStyles)
        {
            ApplyRowStyles(worksheet, snapshot, table, keys, rowNumbers, columns.Count, styleMap);
        }

        // CELL-STYLE L3b: user formatting - AFTER the column and row style, BEFORE conditional formatting
        // (grid layer order: column < row < user < conditional format).
        ApplyUserStyles(worksheet, userStyles, rowIds, columnNumbers, rowNumbers);

        ApplyConditionalFormats(
            worksheet, cells, rowIds, columns, columnNumbers, rowNumbers, formatRules, table.Code, lookups);

        return new ExcelTableBlock(
            instance.TableInstanceId, table.Id, table.Code, sheetName, headerRow, columnRefs, rowRefs,
            groupRows > 0 ? groupRows : null);
    }

    /// <summary>
    /// For each workbook column - the chain of its groups from the root to the nearest one (empty - a column without a group).
    /// An empty result - the table has no group with visible columns.
    /// </summary>
    private static List<List<ColumnHeaderGroupDef>> HeaderGroupPaths(TableDef table, List<ColumnDef> columns)
    {
        var paths = new List<List<ColumnHeaderGroupDef>>(columns.Count);

        if (table.HeaderGroups.Count == 0 || columns.All(c => c.HeaderGroupId is null))
        {
            return paths;
        }

        var byId = table.HeaderGroups.ToDictionary(g => g.Id);

        foreach (var column in columns)
        {
            var path = new List<ColumnHeaderGroupDef>();
            var id = column.HeaderGroupId;

            // Depth is limited by MaxDepth: a tree with a cycle (outside the rules) will not make export loop.
            while (id is { } current && byId.TryGetValue(current, out var group) && path.Count < ColumnHeaderGroupDef.MaxDepth)
            {
                path.Insert(0, group);
                id = group.ParentGroupId;
            }

            paths.Add(path);
        }

        return paths.Max(p => p.Count) == 0 ? [] : paths;
    }

    /// <summary>
    /// Writes group rows: level k - row <c>firstRow + k</c>; adjacent columns of one group at a level - one merged cell.
    /// A column with a shallow chain leaves lower levels empty (the column label is in the last header row).
    /// </summary>
    private static void WriteGroupRows(
        IXLWorksheet worksheet,
        List<List<ColumnHeaderGroupDef>> paths,
        int groupRows,
        int firstRow,
        IXLStyle headerStyle,
        string language,
        List<int> contentLength)
    {
        worksheet.Range(firstRow, 1, firstRow + groupRows - 1, paths.Count).Style = headerStyle;

        for (var level = 0; level < groupRows; level++)
        {
            var start = 0;

            while (start < paths.Count)
            {
                var group = level < paths[start].Count ? paths[start][level] : null;
                var end = start;

                // Span: the same groups at ALL levels up to the current one (higher levels are already merged in their own way).
                while (group is not null
                       && end + 1 < paths.Count
                       && level < paths[end + 1].Count
                       && SamePrefix(paths[start], paths[end + 1], level))
                {
                    end++;
                }

                if (group is not null)
                {
                    var row = firstRow + level;
                    var text = group.HeaderL10n.Get(language) ?? group.Code;

                    worksheet.Cell(row, start + 1).Value = text;

                    if (end > start)
                    {
                        worksheet.Range(row, start + 1, row, end + 1).Merge();
                    }
                    else
                    {
                        Widen(contentLength, start + 1, text.Length);
                    }
                }

                start = end + 1;
            }
        }
    }

    /// <summary>Whether the group chains of two columns match up to and including level <paramref name="level"/>.</summary>
    private static bool SamePrefix(List<ColumnHeaderGroupDef> a, List<ColumnHeaderGroupDef> b, int level)
    {
        for (var i = 0; i <= level; i++)
        {
            if (a[i].Id != b[i].Id)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Puts the column style on its WHOLE data column in one assignment.
    /// </summary>
    /// <remarks>
    /// ⛔ Before directive №14 §3.6 these same four <c>StyleMapper</c> calls
    /// were made for EVERY table cell, including an empty one (<c>continue</c>
    /// came AFTER them). All three style parts - <c>StyleId</c>,
    /// <c>DisplayFormat</c>/<c>Scale</c> and the calculated flag - belong
    /// to the COLUMN, i.e. for 500 rows the same work was repeated 500 times.
    /// Measured at 500 × 60: 530 ms versus 47 ms.
    ///
    /// ⚠ The style goes on a RANGE, not on the sheet column
    /// (<c>worksheet.Column(n).Style</c>), although that would be four times
    /// cheaper still. A sheet carries several tables one under another, and a sheet column
    /// crosses them all: a column style would paint both other tables and
    /// the emptiness under the last one - to the very bottom of the sheet. Measured and verified
    /// on an empty cell outside the range.
    ///
    /// ⚠ Empty cells of the range stay formatted - as they did before the
    /// change. A calculated column in which nothing has been entered yet must be grey:
    /// this is what warns the user that an edit will be rejected.
    /// </remarks>
    private void StyleDataColumns(
        IXLWorksheet worksheet,
        List<ColumnDef> columns,
        IReadOnlyDictionary<int, StyleDef> styleMap,
        StyleSource styleSource,
        ExcelExportOptions options,
        int headerRow,
        int rowCount)
    {
        if (rowCount == 0)
        {
            return;
        }

        var firstRow = headerRow + 1;
        var lastRow = headerRow + rowCount;

        for (var c = 0; c < columns.Count; c++)
        {
            var column = columns[c];
            var style = styleSource.Fresh();

            if (options.IncludeStyles && column.StyleId is { } styleId)
            {
                styleMapper.Apply(style, styleMap.GetValueOrDefault(styleId));
            }

            styleMapper.ApplyNumberFormat(style, column.DisplayFormat, column.Scale);

            // ⛔ Y5-06 (audit 7): a text column gets the text format `@`. Otherwise
            // "12.50" or "01.10" typed into an empty cell Excel turned into a number
            // (12.5, a lost zero), and import got something other than what the person saw when
            // typing. The column's own format (`DisplayFormat`) stays its own.
            if (column.DataType == CellDataType.String && string.IsNullOrWhiteSpace(column.DisplayFormat))
            {
                style.NumberFormat.Format = "@";
            }

            if (IsCalculated(column))
            {
                // ⚠ A calculated cell is marked even before anything
                // is written to it: on reverse import an edit will be
                // rejected, and without the mark it would look like lost work.
                styleMapper.MarkCalculated(style);
            }

            worksheet.Range(firstRow, c + 1, lastRow, c + 1).Style = style;
        }
    }

    /// <summary>Writes values - and only them.</summary>
    /// <remarks>
    /// ⛔ The walk goes over the SLICE, not over a "rows × columns" grid. The slice does not return empty
    /// cells (FR-3.8), so on a document filled to a tenth
    /// this is a tenth of the work. A grid walk would do
    /// <c>worksheet.Cell(r, c)</c> for every cell - i.e. materialize
    /// it in the workbook - and only then find out there is nothing to write.
    ///
    /// ⚠ Cells of rows that are not in the key list are DISCARDED (the <c>rowKeys</c>
    /// check), as are cells of hidden and deleted columns
    /// (the <c>columnNumbers</c> check) - both sets are narrowed deliberately, and
    /// a silent skip is right here: these cells have no place in the workbook.
    /// </remarks>
    private static void WriteValues(
        IXLWorksheet worksheet,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        List<ColumnDef> columns,
        Dictionary<int, int> columnNumbers,
        Dictionary<string, int> rowNumbers,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups,
        List<int> contentLength)
    {
        if (cells.Count == 0)
        {
            return;
        }

        var byRowId = new Dictionary<long, string>(rowIds.Count);
        foreach (var (key, id) in rowIds)
        {
            byRowId[id] = key;
        }

        var byColumnId = new Dictionary<int, ColumnDef>(columns.Count);
        foreach (var column in columns)
        {
            byColumnId[column.Id] = column;
        }

        foreach (var cell in cells)
        {
            if (!byRowId.TryGetValue(cell.Address.TableRowId, out var rowKey)
                || !rowNumbers.TryGetValue(rowKey, out var number)
                || !columnNumbers.TryGetValue(cell.Address.ColumnDefId, out var columnNumber))
            {
                continue;
            }

            WriteValue(
                worksheet.Cell(number, columnNumber),
                byColumnId[cell.Address.ColumnDefId],
                cell.Value,
                lookups);

            Widen(contentLength, columnNumber, DisplayLength(cell.Value, byColumnId[cell.Address.ColumnDefId]));
        }
    }

    /// <summary>Remembers the greatest content length of a sheet column.</summary>
    private static void Widen(List<int> contentLength, int column, int length)
    {
        while (contentLength.Count <= column)
        {
            contentLength.Add(0);
        }

        if (length > contentLength[column])
        {
            contentLength[column] = length;
        }
    }

    /// <summary>
    /// Template ROW style (<c>RowDef.StyleId</c> -> <c>StyleDef</c>) onto the row's data cells - over the column
    /// style, under the user colour and conditional formatting (D-393). The same style that the slice gives
    /// in <c>RowDto.Style</c>; a row without a template description or without a style is not touched.
    /// </summary>
    private void ApplyRowStyles(
        IXLWorksheet worksheet,
        TemplateVersionSnapshot snapshot,
        TableDef table,
        List<string> keys,
        Dictionary<string, int> rowNumbers,
        int columnCount,
        IReadOnlyDictionary<int, StyleDef> styleMap)
    {
        if (columnCount == 0)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (snapshot.RowsByKey.TryGetValue((table.Id, key), out var rowDef)
                && rowDef.StyleId is { } styleId
                && styleMap.TryGetValue(styleId, out var style)
                && rowNumbers.TryGetValue(key, out var number))
            {
                styleMapper.ApplyRowStyle(worksheet.Range(number, 1, number, columnCount).Style, style);
            }
        }
    }

    /// <summary>
    /// User formatting of cells (fill, text colour, bold) over the column style.
    /// </summary>
    /// <remarks>
    /// ⚠ Only cells whose row and column are in the workbook: a hidden/forbidden column (S6) and an invisible row
    /// absent from <paramref name="columnNumbers"/>/<paramref name="rowNumbers"/> are not included - the formatting of such
    /// cells is silently skipped, like their values.
    /// </remarks>
    private void ApplyUserStyles(
        IXLWorksheet worksheet,
        IReadOnlyList<Ecr.Domain.Entities.Documents.CellStyle>? userStyles,
        IReadOnlyDictionary<string, long> rowIds,
        Dictionary<int, int> columnNumbers,
        Dictionary<string, int> rowNumbers)
    {
        if (userStyles is null || userStyles.Count == 0 || rowNumbers.Count == 0)
        {
            return;
        }

        var numberByRowId = new Dictionary<long, int>(rowNumbers.Count);
        foreach (var (rowKey, number) in rowNumbers)
        {
            if (rowIds.TryGetValue(rowKey, out var id))
            {
                numberByRowId[id] = number;
            }
        }

        foreach (var style in userStyles)
        {
            if (!numberByRowId.TryGetValue(style.TableRowId, out var row)
                || !columnNumbers.TryGetValue(style.ColumnDefId, out var column))
            {
                continue;
            }

            styleMapper.ApplyUserStyle(
                worksheet.Cell(row, column).Style,
                new Ecr.Application.Templates.CellFormatDto(style.BackgroundHex, style.ForegroundHex, style.IsBold));
        }
    }

    /// <summary>
    /// Conditional formatting over the column style (FR-2.6/2.7): only columns
    /// that have rules; an empty cell is evaluated as <c>null</c>, as in the grid.
    /// </summary>
    private void ApplyConditionalFormats(
        IXLWorksheet worksheet,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        List<ColumnDef> columns,
        Dictionary<int, int> columnNumbers,
        Dictionary<string, int> rowNumbers,
        IReadOnlyDictionary<string, IReadOnlyList<ConditionalFormatRule>> formatRules,
        string tableCode,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups)
    {
        if (formatRules.Count == 0 || rowNumbers.Count == 0)
        {
            return;
        }

        var values = new Dictionary<(long RowId, int ColumnId), object?>(cells.Count);
        foreach (var cell in cells)
        {
            values[(cell.Address.TableRowId, cell.Address.ColumnDefId)] =
                Ecr.Expressions.Evaluation.CellValueMapping.ToRuleValue(cell.Value);
        }

        // ⛔ Non-disclosure: a rule's source column ("row status") is taken ONLY from columns that made it into the workbook
        // (`columns` - without hidden and access-forbidden ones); invisible → the rule is not applied.
        var byCode = columns
            .GroupBy(c => c.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var column in columns)
        {
            var rules = Ecr.Application.Templates.ConditionalFormatEvaluator.RulesFor(formatRules, column.Code);
            if (rules.Count == 0)
            {
                continue;
            }

            foreach (var (rowKey, number) in rowNumbers)
            {
                var rowId = rowIds[rowKey];
                values.TryGetValue((rowId, column.Id), out var value);

                // LP-30: a reference-book column's own value for text rules is the record CODE, not the Id (as in the grid).
                if (column.LookupRegistryDefId is { } ownRegistry && lookups.TryGetValue(ownRegistry, out var ownEntries))
                {
                    value = Ecr.Application.Templates.ConditionalFormatEvaluator.WithEntryCode(value, ownEntries);
                }

                var context = new Ecr.Application.Templates.RuleCellContext(
                    tableCode,
                    rowKey,
                    (string code, out object? found) =>
                    {
                        found = null;
                        if (!byCode.TryGetValue(code, out var source))
                        {
                            return false;
                        }

                        values.TryGetValue((rowId, source.Id), out found);

                        // Reference book - the record CODE (as in the workbook), not the Id.
                        if (source.LookupRegistryDefId is { } registryId && lookups.TryGetValue(registryId, out var entries))
                        {
                            found = Ecr.Application.Templates.ConditionalFormatEvaluator.WithEntryCode(found, entries);
                        }

                        return true;
                    });

                if (Ecr.Application.Templates.ConditionalFormatEvaluator.Evaluate(rules, value, context) is { } format)
                {
                    styleMapper.ApplyConditional(
                        worksheet.Cell(number, columnNumbers[column.Id]).Style, format);
                }
            }
        }
    }

    /// <summary>
    /// Puts a string into a cell AS TEXT (PM-PASS-A-P3 item 5).
    /// </summary>
    /// <param name="cell">Cell.</param>
    /// <param name="text">Value text.</param>
    public static void WriteText(IXLCell cell, string text)
    {
        ArgumentNullException.ThrowIfNull(cell);

        // ⚠ ClosedXML reads the leading apostrophe of an assigned string as Excel's "text prefix" and DROPS it from
        // the value - re-import would show this as a change. An extra apostrophe in front is eaten instead of the real one.
        cell.Value = text.StartsWith('\'') ? "'" + text : text;
    }

    /// <summary>Puts a cell value by its type.</summary>
    /// <remarks>
    /// ⚠ The type is taken from <c>ColumnDef</c>, not "as it lies". A number stored
    /// as text is not summed in Excel, and a date stored as a number shows
    /// 45 000 - both cases look like corrupted data, although the data is intact.
    /// </remarks>
    private static void WriteValue(
        IXLCell cell,
        ColumnDef column,
        CellValueData value,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups)
    {
        if (value.IsEmpty)
        {
            return;
        }

        switch (column.DataType)
        {
            case CellDataType.Int or CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated:
                if (value.ValueNumeric is { } number)
                {
                    cell.Value = number;
                }
                else if (column.DataType is CellDataType.Formula or CellDataType.Calculated
                    && value.ValueString is { } formulaText)
                {
                    // Text result (bridge, "No - Нет") - a string cell.
                    cell.Value = formulaText;
                }

                break;

            case CellDataType.Bool:
                if (value.ValueBool is { } flag)
                {
                    cell.Value = flag;
                }

                break;

            case CellDataType.Date:
                if (value.ValueDate is { } date)
                {
                    cell.Value = date;
                }

                break;

            case CellDataType.Lookup:
                // ⚠ The reference book RECORD CODE goes into the workbook, not its identifier.
                // The identifier means nothing to a person and does not survive
                // transfer between environments; the code does.
                if (value.ValueRegistryEntryId is { } entryId
                    && column.LookupRegistryDefId is { } registryId
                    && lookups.TryGetValue(registryId, out var entries)
                    && entries.TryGetValue(entryId, out var code))
                {
                    cell.Value = code;
                }
                else if (value.ValueRegistryEntryId is { } orphan)
                {
                    cell.Value = orphan.ToString(CultureInfo.InvariantCulture);
                }

                break;

            case CellDataType.Unit:
                if (value.ValueUnitId is { } unitId)
                {
                    cell.Value = unitId;
                }

                break;

            default:
                if (value.ValueString is { } text)
                {
                    WriteText(cell, text);
                }

                break;
        }
    }

    /// <summary>Writes formulas in a second pass, when all coordinates are already known.</summary>
    /// <remarks>
    /// ⚠ Precisely a second pass. A formula may refer to a table that has not yet been
    /// exported; translating during the first pass would give
    /// <c>#REF!</c> depending on sheet order - i.e. reproducibly wrong.
    ///
    /// ⛔ `V-10`: a formula goes exactly where the system calculates it
    /// (<c>RecalculationService.Targets</c>), and is translated SEPARATELY for each
    /// cell - with that cell's table and row: <c>[A] * 2</c> in row 7 is
    /// <c>A7*2</c>, not <c>#REF!*2</c>. Before that a column formula was translated once
    /// without context and put only in the FIRST row.
    ///
    /// ⚠ Decision for what cannot be reproduced (a reference to another period,
    /// a predicate, a methodology dialect, an unknown function): the cell stays
    /// a VALUE, without a formula. Excel does not show <c>#REF!</c> where the system has
    /// a number, and import takes nothing from a calculated cell anyway. Likewise
    /// for a cell claimed by TWO formulas (column and row): which of them is
    /// right is decided by the recalculation, not the workbook. And for a cell with a number typed over its formula.
    ///
    /// ⚠ A row formula WITHOUT a column ("all columns of the row") is not written to the workbook:
    /// it would land in both text columns and dates.
    /// </remarks>
    private void WriteFormulas(
        XLWorkbook workbook,
        TemplateVersionSnapshot snapshot,
        IReadOnlyList<ExcelTableBlock> blocks,
        IReadOnlyList<FormulaDependency> graph,
        IReadOnlySet<Ecr.Application.Documents.ExportCell> typed)
    {
        // ⛔ RS: formula references address the TABLES OF THEIR OWN "view" - a copy reads the tables of its copy, other sheets read the
        // originals (like the recalculation: `CopyScope`). The coordinate map is built once per copy (`0` - the originals).
        var allTables = snapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var coordinatesByCopy = new Dictionary<long, Dictionary<(string, string, string), string>>();

        Dictionary<(string, string, string), string> CoordinatesOf(ExcelTableBlock owner)
        {
            var copyKey = owner.SheetCopyId ?? 0;
            if (!coordinatesByCopy.TryGetValue(copyKey, out var found))
            {
                var sheetOfCopy = allTables[owner.TableDefId].SheetDefId;
                found = coordinatesByCopy[copyKey] = Coordinates(
                    [.. blocks.Where(b => b.SheetCopyId is null
                                          ? copyKey == 0 || allTables[b.TableDefId].SheetDefId != sheetOfCopy
                                          : b.SheetCopyId == copyKey)]);
            }

            return found;
        }

        // ⛔ FR-0.2: a formula range is the rows that PUBLICATION expanded, not everything between the ends per the
        // workbook layout (the layout follows the current Ordinal, which a presentational edit could have changed).
        // The graph is empty (draft, exporter without the port) - `PublishedRangesOf` gives `null`, and the range,
        // as before, follows the layout: the recalculation then also reads the current order.
        var edgesByFormula = Ecr.Application.Recalculation.PublishedRanges.EdgesByFormula(graph);
        var resolver = new Ecr.Expressions.Binding.ReferenceResolver(snapshot);
        var rangesByFormula = new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<string>>?>();
        var rowKeys = new Ecr.Application.Recalculation.FormulaRowKeys();

        IReadOnlyDictionary<int, IReadOnlyList<string>>? PublishedRangesOf(TableDef owner, FormulaDef formula)
        {
            if (rangesByFormula.TryGetValue(formula.Id, out var cached))
            {
                return cached;
            }

            IReadOnlyDictionary<int, IReadOnlyList<string>>? ranges = null;

            if (edgesByFormula.TryGetValue(formula.Id, out var edges)
                && formula.Dialect == ExpressionDialect.Template)
            {
                var parsed = new Ecr.Expressions.Parsing.Parser().Parse(formula.Expression, ExpressionDialect.Template);

                if (parsed.IsSuccess && parsed.Expression is not null)
                {
                    ranges = Ecr.Application.Recalculation.PublishedRanges.Resolve(
                        formula, parsed.Expression.Root, owner, allTables, resolver, rowKeys, edges);
                }
            }

            rangesByFormula[formula.Id] = ranges;
            return ranges;
        }

        // RS: by BLOCKS (the original and each copy - its own block), not by template tables.
        foreach (var block in blocks)
        {
            if (!allTables.TryGetValue(block.TableDefId, out var table) || table.IsDeleted)
            {
                continue;
            }

            var coordinates = CoordinatesOf(block);
            var worksheet = workbook.Worksheet(block.SheetName);
            var targets = new Dictionary<(string RowKey, int ColumnDefId), List<FormulaDef>>();
            var rowsByKey = block.Rows.ToLookup(r => r.RowKey, StringComparer.Ordinal);

            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted && f.ColumnDefId is not null))
            {
                foreach (var row in Rows(block, rowsByKey, formula, rowKeys.Of(table, formula)))
                {
                    var key = (row.RowKey, formula.ColumnDefId!.Value);

                    if (!targets.TryGetValue(key, out var list))
                    {
                        targets[key] = list = [];
                    }

                    list.Add(formula);
                }
            }

            var rowNumbers = block.Rows.ToDictionary(r => r.RowKey, r => r.Number, StringComparer.Ordinal);

            foreach (var ((rowKey, columnDefId), formulas) in targets)
            {
                var column = block.Columns.FirstOrDefault(c => c.ColumnDefId == columnDefId);

                // A typed number stays a number: as a formula it would show another one than the page, and pass it on to the cells that read it.
                if (column is null || formulas.Count != 1
                    || typed.Contains(new Ecr.Application.Documents.ExportCell(block.TableInstanceId, rowKey, columnDefId)))
                {
                    continue;
                }

                var translated = formulaTranslator.ToExcel(
                    formulas[0].Expression, coordinates,
                    new FormulaContext(table.Code, rowKey, PublishedRangesOf(table, formulas[0])));

                if (string.IsNullOrEmpty(translated) || FormulaTranslator.IsBroken(translated))
                {
                    continue;
                }

                worksheet.Cell(rowNumbers[rowKey], column.Number).FormulaA1 = translated;
            }
        }
    }

    /// <summary>Block rows that the formula calculates - the same rule as in the recalculation.</summary>
    private static IEnumerable<ExcelRowRef> Rows(
        ExcelTableBlock block, ILookup<string, ExcelRowRef> rowsByKey, FormulaDef formula, string? rowKey)
    {
        if (formula.Scope == FormulaScope.Column)
        {
            return block.Rows;
        }

        return rowKey is null ? [] : rowsByKey[rowKey];
    }

    /// <summary>Map <c>(TableCode, RowKey, ColumnCode)</c> → Excel address.</summary>
    private static Dictionary<(string, string, string), string> Coordinates(
        IReadOnlyList<ExcelTableBlock> blocks)
    {
        var map = new Dictionary<(string, string, string), string>();

        foreach (var block in blocks)
        {
            // ⛔ X-7 (audit 2026-11): an apostrophe inside a sheet name in a reference is doubled
            // (Excel syntax: 'Operator''s site'!B3), otherwise the formula is syntactically broken.
            var quotedSheetName = block.SheetName.Replace("'", "''", StringComparison.Ordinal);

            foreach (var column in block.Columns)
            {
                var letter = XLHelper.GetColumnLetterFromNumber(column.Number);

                foreach (var row in block.Rows)
                {
                    // A sheet name in a reference is in apostrophes: sheet codes
                    // can contain spaces, and without them Excel reads the formula up to the
                    // first space.
                    map[(block.TableCode, row.RowKey, column.Code)] =
                        $"'{quotedSheetName}'!{letter}{row.Number.ToString(CultureInfo.InvariantCulture)}";
                }
            }
        }

        return map;
    }

    /// <summary>Codes of reference book records used by lookup columns.</summary>
    /// <remarks>
    /// Per reference book, not per cell: in a 500-row table the same
    /// lookup occurs 500 times, and a query for each would mean 500
    /// calls for the sake of two dozen codes.
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>>> LookupsAsync(
        TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        var registryIds = snapshot.ColumnsById.Values
            .Where(c => !c.IsDeleted && c.LookupRegistryDefId is not null)
            .Select(c => c.LookupRegistryDefId!.Value)
            .Distinct()
            .ToList();

        var result = new Dictionary<int, IReadOnlyDictionary<long, string>>();

        foreach (var registryId in registryIds)
        {
            // Permits PRMG: for a group target - records of member registries labelled "number - type" (the number is unique only within a type).
            var entries = await Ecr.Application.Permits.Groups.LookupTargetEntries
                .ListAsync(registries, groups, registryId, ct).ConfigureAwait(false);

            result[registryId] = entries
                .GroupBy(e => e.Entry.Id)
                .ToDictionary(
                    g => g.Key,
                    g => Ecr.Application.Permits.Groups.LookupTargetEntries.Label(g.First().Entry.Code, g.First().TypeCode));
        }

        return result;
    }

    /// <summary>
    /// Puts the workbook map into the hidden sheet.
    /// </summary>
    /// <remarks>
    /// ⛔ The map is written in CHUNKS by rows: a cell in Excel cannot hold more
    /// than 32 767 characters, and a real document's map is hundreds of kilobytes
    /// (`A7-29`). A single value failed on every non-synthetic document,
    /// and only after the whole workbook had been built.
    ///
    /// ⚠ Chunks go in column A one per row and are reassembled by
    /// simple concatenation. Splitting the JSON by field rows would look neater
    /// and be more fragile in substance: any change to the map shape would break
    /// reading of old workbooks.
    /// </remarks>
    private static void WriteMap(XLWorkbook workbook, ExcelWorkbookMap map)
    {
        var sheet = workbook.Worksheets.Add(ExcelWorkbookMap.SheetName);
        var json = JsonSerializer.Serialize(map, MapOptions);

        for (var offset = 0; offset < json.Length; offset += ExcelWorkbookMap.ChunkSize)
        {
            var length = Math.Min(ExcelWorkbookMap.ChunkSize, json.Length - offset);

            sheet.Cell((offset / ExcelWorkbookMap.ChunkSize) + 1, 1).Value =
                json.Substring(offset, length);
        }

        sheet.Hide();
    }

    /// <summary>Map blocks with cell fingerprints of each row: calculated (P3) and entered (AN-118).</summary>
    /// <remarks>
    /// ⛔ AN-118 (R1-01): the fingerprint of entered cells is what stood in the workbook at
    /// EXPORT; without it the preview cannot tell a person's edit from a value
    /// that remained from export, in a row changed after the export.
    /// ⚠ Computed from the sheet already AFTER values are written - by the same rule
    /// (<see cref="CalculatedCellFingerprint.Of"/>) by which import will read the workbook.
    /// </remarks>
    private static List<ExcelTableBlock> Fingerprinted(XLWorkbook workbook, IReadOnlyList<ExcelTableBlock> blocks)
        => [.. blocks.Select(block =>
        {
            var hasCalculated = block.Columns.Any(c => c.IsCalculated);
            var hasEntered = block.Columns.Any(c => !c.IsCalculated);

            if (!hasCalculated && !hasEntered)
            {
                return block;
            }

            var worksheet = workbook.Worksheet(block.SheetName);

            // ⛔ Y5-01: fingerprints of row labels and column headers - import checks against them
            // that rows or columns have not been sorted, inserted or deleted in Excel.
            return LayoutFingerprint.Stamp(worksheet, block with
            {
                Rows = [.. block.Rows.Select(row => row with
                {
                    Calc = hasCalculated ? CalculatedCellFingerprint.OfRow(worksheet, block.Columns, row.Number) : null,
                    Cells = hasEntered ? EnteredCellFingerprint.OfRow(worksheet, block.Columns, row.Number) : null,
                })],
            });
        })];

    /// <summary>Whether the system calculates the cells of this column.</summary>
    private static bool IsCalculated(ColumnDef column)
        => column.DataType is CellDataType.Formula or CellDataType.Calculated || column.IsReadOnly;

    /// <summary>Sheet name: short, without forbidden characters and unique.</summary>
    /// <remarks>
    /// ⚠ Excel silently refuses to create a sheet with a too long or
    /// duplicate name. Truncating and de-duplicating names has to be done here, otherwise export
    /// fails on a workbook in which two sheets start the same way - and in real
    /// templates they do start that way.
    /// </remarks>
    private static string SheetName(
        SheetDef sheet, SheetCopyGroupInfo? group, long copyKey, string language, HashSet<string> used)
    {
        var baseName = SheetCopyNaming.Effective(sheet.NameL10n, group?.NameOverride).Get(language) ?? sheet.Code;
        var clean = CleanSheetName(baseName, sheet.Code);

        if (group is not { Copies.Count: > 0 })
        {
            return UniqueName(clean, used);
        }

        // ⛔ RS: "<Name> N" - the number MUST NOT be cut by Excel's 31-character limit (otherwise "Stacks 2" and "Stacks 3" would merge
        // into "~2"): the name is cut, and " N" stays. The original of a group with copies is "<Name> 1".
        var ordinal = copyKey == 0
            ? DocumentSheetOriginalOrdinal
            : group.Copies.FirstOrDefault(c => c.SheetCopyId == copyKey)?.Ordinal ?? (short)(DocumentSheetOriginalOrdinal + 1);
        var tail = " " + ordinal.ToString(CultureInfo.InvariantCulture);
        if (clean.Length + tail.Length > MaxSheetNameLength)
        {
            clean = clean[..(MaxSheetNameLength - tail.Length)].TrimEnd();
        }

        return UniqueName(clean + tail, used);
    }

    /// <summary>Number of the original in the group (<c>DocumentSheet.OriginalOrdinal</c>).</summary>
    private const short DocumentSheetOriginalOrdinal = Ecr.Domain.Entities.Documents.DocumentSheet.OriginalOrdinal;

    /// <summary>Name without forbidden characters, no longer than the Excel limit; empty - a fallback.</summary>
    private static string CleanSheetName(string raw, string fallback)
    {
        var name = raw;

        foreach (var symbol in ForbiddenInSheetName)
        {
            name = name.Replace(symbol, ' ');
        }

        // ⛔ X-7 (audit 2026-11): Excel forbids an apostrophe at the start and end of a name and reserves "History".
        name = TrimSheetName(name);
        if (string.Equals(name, "History", StringComparison.OrdinalIgnoreCase))
        {
            name += " 1";
        }

        if (name.Length == 0)
        {
            name = fallback;
        }

        // A cut at the Excel limit may again leave an apostrophe or space at the end.
        return name.Length > MaxSheetNameLength ? TrimSheetName(name[..MaxSheetNameLength]) : name;
    }

    /// <summary>Strips spaces and apostrophes from the edges of a sheet name (X-7).</summary>
    private static string TrimSheetName(string name)
    {
        var trimmed = name.Trim();
        while (trimmed.Length > 0 && (trimmed[0] == '\'' || trimmed[^1] == '\''))
        {
            trimmed = trimmed.Trim('\'').Trim();
        }

        return trimmed;
    }

    /// <summary>De-duplicates a name against already used ones with the suffix <c>~n</c>.</summary>
    private static string UniqueName(string name, HashSet<string> used)
    {
        var candidate = name;
        var suffix = 2;

        while (!used.Add(candidate))
        {
            var tail = $"~{suffix.ToString(CultureInfo.InvariantCulture)}";
            candidate = name.Length + tail.Length > MaxSheetNameLength
                ? name[..(MaxSheetNameLength - tail.Length)] + tail
                : name + tail;

            suffix++;
        }

        return candidate;
    }

    /// <summary>
    /// Provider of INDIVIDUAL style values for assignment to a range.
    /// </summary>
    /// <remarks>
    /// ⛔ ClosedXML does not let you create an <c>IXLStyle</c> outside a workbook: <c>XLStyle</c>
    /// in the package is <c>internal</c>. All that remains is to take a style from a cell;
    /// and a style taken from a workbook or sheet (<c>worksheet.Style</c>) is a LIVE
    /// proxy to their DEFAULT style, and editing such a "sample" repaints
    /// the whole sheet silently. This defect once already invalidated a measurement:
    /// the variant "build the style on <c>worksheet.Style</c>" showed 5 ms versus
    /// 530 ms precisely because it did no work.
    ///
    /// ⚠ Each sample is a NEW cell of the helper workbook, not a cleared old one.
    /// Clearing would give one more way to silently carry the style of one column
    /// over to another; there are a few thousand new cells here for the whole export, and this workbook
    /// is never saved.
    /// </remarks>
    private sealed class StyleSource : IDisposable
    {
        private readonly XLWorkbook _workbook = new();
        private readonly IXLWorksheet _sheet;
        private int _row;

        public StyleSource() => _sheet = _workbook.Worksheets.Add("s");

        /// <summary>Clean default style that can be freely modified.</summary>
        public IXLStyle Fresh() => _sheet.Cell(++_row, 1).Style;

        public void Dispose() => _workbook.Dispose();
    }
}

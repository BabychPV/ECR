using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Формати вивантаження документа (ФВ-4.1, ФВ-4.2).</summary>
/// <remarks>
/// ⚠ Тип вмісту при завантаженні визначається за САМИМ вмістом: сховище експорту
/// пам'ятає лише байти й документ, а <c>exportId</c> лишається 32 hex-символами
/// для всіх форматів — на цю форму спирається <c>resultUrl</c> задачі (UX-09).
/// </remarks>
public static class DocumentExportFormat
{
    public const string Xlsx = "xlsx";
    public const string Csv = "csv";
    public const string Json = "json";

    /// <summary>Нормалізує формат запиту; <c>null</c> — формат невідомий.</summary>
    public static string? Normalize(string? format)
        => (format ?? Xlsx).Trim().ToLowerInvariant() switch
        {
            Xlsx => Xlsx,
            Csv => Csv,
            Json => Json,
            _ => null,
        };

    /// <summary>
    /// Тип вмісту й розширення за вмістом: JSON починається з <c>{</c>; zip без
    /// <c>[Content_Types].xml</c> — архів CSV; решта — книга xlsx.
    /// </summary>
    public static (string ContentType, string Extension) OfContent(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length > 0 && content[0] == (byte)'{')
        {
            return ("application/json", "json");
        }

        try
        {
            using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            if (zip.GetEntry("[Content_Types].xml") is null)
            {
                return ("application/zip", "zip");
            }
        }
        catch (InvalidDataException)
        {
            // Не zip — віддаємо як книгу, як і до ФВ-4.2.
        }

        return ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "xlsx");
    }
}

/// <summary>Вивантаження документа за період у CSV (zip, файл на таблицю) або JSON (ФВ-4.2).</summary>
/// <remarks>
/// Та сама семантика значень, що й у <c>ExcelExporter</c>: видимі колонки, порядок
/// рядків за шаблоном, довідник — кодом запису, одиниця — її ідентифікатором.
/// ⛔ Десяткові — рядком в інваріантній культурі, без проходу через <c>double</c>:
/// 16 знаків після коми <c>double</c> не тримає.
/// </remarks>
public sealed class DocumentDataExporter(
    ICellStore cellStore,
    IRowStore rowStore,
    IMetadataCache metadata,
    IRegistryStore registries,
    IMethodologyStore? methodologies = null,
    ICalculationResultStore? results = null,
    IDocumentHeaderStore? headers = null,
    IFormulaEngine? formulaEngine = null,
    Microsoft.Extensions.Logging.ILogger<Calculations.CalculatedCellOverlay>? overlayLog = null,
    Permits.Groups.IPermitGroupResolver? groups = null,
    IArchivedCalculationSnapshot? archivedCalculations = null,
    // ⛔ S-2 (аудит 17.12): період має бути в проєкті документа ДО створення екземплярів. Необов'язковий лише заради
    // тестів, що конструюють експортер вручну; у контейнері розв'язується завжди.
    IPeriodStore? periods = null,

    // Which month owns the number of a column. `null` (tests that build the exporter by hand) - the month of the file.
    IMonthColumnRouter? monthRouter = null,

    // What the page says about its numbers. `null` (tests that build the exporter by hand) - nothing.
    ExportMarksReader? marks = null,

    // F337: tables of source events, whose rows stand in every month. `null` (tests that build the exporter by hand) - none.
    IMonthlyEventTables? eventTables = null)
{
    private const string RowKeyHeader = "rowKey";

    /// <summary>The month of a row, in the file of a table that has its own rows in every month.</summary>
    private const string PeriodHeader = "period";

    /// <summary>Порожня карта формул — для таблиці без формульних колонок або коли їх не просили.</summary>
    private static readonly IReadOnlyDictionary<string, string> NoFormulas =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Будує файл вивантаження.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період вивантаження.</param>
    /// <param name="format"><c>csv</c> чи <c>json</c> (ФВ-4.2).</param>
    /// <param name="includeFormulas">
    /// Додати формули (ФВ-4.2). На відміну від <c>ExcelExportOptions.IncludeFormulas</c>
    /// у <c>ExcelExporter</c> тут вираз НЕ транслюється в Excel-синтаксис: сітки
    /// клітинок нема, тож координати транслювати нема куди. Вивантажується сирий
    /// текст <c>FormulaDef.Expression</c> мовою редактора виразів проєкту.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<byte[]> ExportAsync(
        long documentId, int periodKey, string format, bool includeFormulas, CancellationToken ct)
        => ExportAsync(documentId, periodKey, format, includeFormulas, hiddenTables: null, hiddenColumns: null, ct);

    /// <summary>Будує файл вивантаження без таблиць і колонок під забороною (S6, ФВ-6.6).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період вивантаження.</param>
    /// <param name="format"><c>csv</c> чи <c>json</c> (ФВ-4.2).</param>
    /// <param name="includeFormulas">Додати формули (ФВ-4.2).</param>
    /// <param name="hiddenTables">
    /// Таблиці, яких немає у файлі; <c>null</c> — завдання до S6 (без фільтра).
    /// </param>
    /// <param name="hiddenColumns">Колонки, яких немає у файлі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="language">Мова підписів полів шапки (A2-12); <c>null</c> — англійська.</param>
    /// <param name="namedMonths">Approved months the file may name next to a column added after them; <c>null</c> - none.</param>
    /// <param name="tellsOutOfDate">The file may say that results are out of date (<see cref="ExcelExportOptions.TellsOutOfDate"/>).</param>
    public async Task<byte[]> ExportAsync(
        long documentId, int periodKey, string format, bool includeFormulas,
        IReadOnlyCollection<int>? hiddenTables, IReadOnlyCollection<int>? hiddenColumns, CancellationToken ct,
        string? language = null, Security.NamedMonths? namedMonths = null, bool tellsOutOfDate = false)
    {
        // B-16: спільний валідатор зовнішнього ключа періоду (`PeriodKey.Parse`),
        // не первинний конструктор — інші читання того самого документа
        // (`GetDocumentTablesHandler`) вже відмовляють на невірному
        // `periodKey`, а вивантаження CSV/JSON мовчки приймало його.
        var key = PeriodKey.Parse(periodKey);
        // ⛔ S-2 (аудит 17.12, CNT-4): періоду немає в проєкті документа — відмова ДО `EnsureTableInstancesAsync`.
        await DocumentPeriodGuard.RequireAsync(periods, documentId, periodKey, ct).ConfigureAwait(false);
        // ⛔ Екземпляри таблиць створюються при ПЕРШОМУ відкритті документа
        // (`GetDocumentTablesHandler`, `A7-30`). Документ, створений і ще не
        // відкритий, їх не має, і вивантаження CSV/JSON відмовляв «документа не існує або він
        // порожній» — хоча документ є і шаблон дає йому таблиці (UX-прохід
        // 2026-09-24, живий стенд). Виклик ідемпотентний.
        await rowStore.EnsureTableInstancesAsync(documentId, key, ct).ConfigureAwait(false);
        // ⛔ RS: CSV/JSON — формат «таблиця за кодом», без копій: файл і ключ об'єкта називає код таблиці, тож копії,
        // що мають ті самі коди, зливалися б з оригіналом (або падали на дублі). Копії виходять у xlsx
        // (`ExcelExporter`: аркуш «<Назва> N» на кожну).
        var instances = (await rowStore.GetTableInstancesAsync(documentId, key, ct).ConfigureAwait(false))
            .Where(i => i.SheetCopyId is null)
            .ToList();
        if (instances.Count == 0)
        {
            throw new NotFoundException(
                "ECR-DOC-0404",
                $"Document {documentId} for period {periodKey} does not exist or is empty.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.periodEmpty",
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

        var snapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);

        // ⛔ S6 (ФВ-6.6): таблиці під забороною вилучаються ДО читання — ні
        // файлу CSV, ні об'єкта JSON, ні значень. Той самий фільтр, що й у xlsx
        // (`ExcelExporter`).
        var hidden = hiddenTables?.ToHashSet() ?? [];
        instances = [.. instances.Where(i => !hidden.Contains(i.TableDefId))];

        var byTableDef = instances.ToDictionary(i => i.TableDefId);
        var ids = instances.Select(i => i.TableInstanceId).ToList();
        var rowIds = await rowStore.GetRowIdsBatchAsync(ids, key, ct).ConfigureAwait(false);
        var slices = await cellStore.ReadSlicesAsync(ids, key, ct).ConfigureAwait(false);
        var content = await Security.LateRows
            .ContentAsync(rowStore, Security.LateRowsOf.Page, key, rowIds, slices, ct, snapshot).ConfigureAwait(false);
        (rowIds, slices) = (content.RowIds, content.Cells);
        var stored = slices;
        var approvedWithout = (namedMonths ?? Security.NamedMonths.None).Of(content.Late);

        // ⛔ F-02: колонка `Calculated` і розрахункові рядки — числом методології, як у сітці й xlsx
        // (`ShownResults`). Порти необов'язкові лише заради тестів.
        // ✎ P6b (§10.4): період із маркером знімка архіву — прив'язки й числа знімка (`archivedCalculations`).
        if (methodologies is not null && results is not null)
        {
            slices = await new Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations, overlayLog)
                .ApplyAsync(documentId, periodKey, snapshot, instances, rowIds, slices, ct)
                .ConfigureAwait(false);
        }

        slices = (await new Recalculation.ColumnDefaultValues(metadata, registries)
                .ForSnapshotAsync(snapshot, ct).ConfigureAwait(false))
            .Complete(slices, instances, rowIds, key);
        var lookups = await LookupsAsync(snapshot, ct).ConfigureAwait(false);
        var found = marks is null
            ? ExportMarks.None
            : await marks.ReadAsync(
                new ExportContent(documentId, key, snapshot, instances, rowIds, stored)
                {
                    HiddenColumns = hiddenColumns ?? [], TellsOutOfDate = tellsOutOfDate, Language = language,
                },
                ct).ConfigureAwait(false);
        var marksOf = found.IsEmpty ? null : ExportTableMarks.ByInstance(found);

        var (eventIds, eventMonths) = await new EventMonthsExport(
                eventTables, metadata, rowStore, cellStore, registries,
                methodologies is not null && results is not null
                    ? new Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations, overlayLog)
                    : null,
                marks)
            .ReadAsync(
                new EventMonthsRequest(
                    documentId, periodKey, snapshot, hidden, hiddenColumns ?? [], namedMonths ?? Security.NamedMonths.None, tellsOutOfDate, language),
                ct).ConfigureAwait(false);
        var lookupsOf = new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>>> { [snapshot.TemplateVersionId] = lookups };
        foreach (var version in eventMonths.Select(m => m.Snapshot).DistinctBy(s => s.TemplateVersionId)
                     .Where(s => s.TemplateVersionId != snapshot.TemplateVersionId))
        {
            lookupsOf[version.TemplateVersionId] = await LookupsAsync(version, ct).ConfigureAwait(false);
        }

        var tables = new List<ExportTable>();
        foreach (var sheet in snapshot.Sheets.Where(s => !s.IsDeleted).OrderBy(s => s.Ordinal))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted && byTableDef.ContainsKey(t.Id)).OrderBy(t => t.Ordinal))
            {
                var instanceId = byTableDef[table.Id].TableInstanceId;
                var months = eventIds.Contains(table.Id) ? eventMonths.Where(m => m.TableDefId == table.Id).ToList() : [];
                if (months.Count > 0)
                {
                    // Every month that has events, each named; the codes are those of the file even where a month stands on another version.
                    tables.AddRange(months.Select(m => Build(
                        m.Sheet, m.Table, m.Snapshot, lookupsOf[m.Snapshot.TemplateVersionId], m.RowIds, m.Cells,
                        includeFormulas && m.Snapshot.TemplateVersionId == snapshot.TemplateVersionId, hidden, m.HiddenColumns) with
                    {
                        Sheet = sheet.Code,
                        Table = table.Code,
                        PeriodKey = m.PeriodKey,
                        Marks = ExportTableMarks.ByInstance(m.Marks).GetValueOrDefault(m.Instance.TableInstanceId) ?? ExportTableMarks.None,
                    }));
                    continue;
                }

                tables.Add(Build(
                    sheet, table, snapshot, lookups,
                    rowIds.GetValueOrDefault(instanceId) ?? new Dictionary<string, long>(),
                    slices.GetValueOrDefault(instanceId) ?? [],
                    includeFormulas,
                    hidden,
                    hiddenColumns) with
                {
                    ApprovedMonthsWithout = table.Columns
                        .Where(c => approvedWithout.ContainsKey((instanceId, c.Id)))
                        .ToDictionary(c => c.Code, c => approvedWithout[(instanceId, c.Id)], StringComparer.Ordinal),
                    Marks = marksOf?.GetValueOrDefault(instanceId) ?? ExportTableMarks.None,
                    PeriodKey = eventIds.Contains(table.Id) ? periodKey : null,
                });
            }
        }

        // A2-12: поля шапки з підписами. Права: шапка читається за правилом
        // документа (див. `DocumentHeaderExport`), окремого рівня Deny для поля
        // шапки в системі немає.
        var header = await DocumentHeaderExport
            .ReadAsync(headers, registries, snapshot, documentId, language, ct, groups).ConfigureAwait(false);

        // Only the list of the columns added after an approval names periods.
        var periodKind = periods is not null && tables.Exists(t => t.ApprovedMonthsWithout.Count > 0)
            ? (await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false))?.ToString()
            : null;
        return format == DocumentExportFormat.Csv
            ? Zip(tables, header, found.Texts, periodKind)
            : Json(documentId, periodKey, snapshot.TemplateVersionId, tables, header);
    }

    /// <summary>Текст значення комірки; <c>null</c> — порожньо.</summary>
    public static string? FormatValue(
        ColumnDef column, CellValueData value, IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(lookups);
        if (value.IsEmpty)
        {
            return null;
        }

        return column.DataType switch
        {
            // Formula/Calculated: число — як раніше; текстовий результат (міст, «No - Нет») — ValueString.
            CellDataType.Formula or CellDataType.Calculated => value.ValueNumeric is { } fn
                ? Number(fn, column.Scale)
                : value.ValueString,
            _ when IsNumeric(column) => value.ValueNumeric is { } n ? Number(n, column.Scale) : null,
            CellDataType.Bool => value.ValueBool is { } b ? (b ? "true" : "false") : null,
            CellDataType.Date => value.ValueDate?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            CellDataType.Lookup => value.ValueRegistryEntryId is not { } id
                ? null
                : column.LookupRegistryDefId is { } reg && lookups.TryGetValue(reg, out var e) && e.TryGetValue(id, out var code)
                    ? code
                    : id.ToString(CultureInfo.InvariantCulture),
            CellDataType.Unit => value.ValueUnitId?.ToString(CultureInfo.InvariantCulture),
            _ => value.ValueString,
        };
    }

    private static bool IsNumeric(ColumnDef column)
        => column.DataType is CellDataType.Int or CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated;

    /// <summary>Число за масштабом колонки — доповнене нулями, але ніколи не округлене.</summary>
    internal static string Number(decimal value, byte? scale)
        => scale is { } s && decimal.Round(value, s) == value
            ? value.ToString("F" + s.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
            : value.ToString(CultureInfo.InvariantCulture);

    private ExportTable Build(
        SheetDef sheet,
        TableDef table,
        TemplateVersionSnapshot snapshot,
        IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>> lookups,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlyList<CellRecord> cells,
        bool includeFormulas,
        IReadOnlyCollection<int> hiddenTables,
        IReadOnlyCollection<int>? hiddenColumns)
    {
        // ⛔ S6: колонка під забороною — як прихована: ні коду в заголовку, ні
        // значень, ні виразу формули.
        var columns = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && hiddenColumns?.Contains(c.Id) != true)
            .OrderBy(c => c.Ordinal)
            .ToList();
        var byColumn = columns.ToDictionary(c => c.Id);
        // The rows stand as on the screen and in the workbook (owner's rule): one order for all of them.
        var keys = Paging.TableRowOrder.Of(rowIds, table).ConvertAll(r => r.RowKey);
        var keyById = rowIds.ToDictionary(p => p.Value, p => p.Key);
        var values = keys.ToDictionary(k => k, _ => new Dictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal);

        foreach (var cell in cells)
        {
            if (keyById.TryGetValue(cell.Address.TableRowId, out var rowKey)
                && byColumn.TryGetValue(cell.Address.ColumnDefId, out var column)
                && FormatValue(column, cell.Value, lookups) is { } text)
            {
                values[rowKey][column.Code] = text;
            }
        }

        var formulas = includeFormulas ? ColumnFormulas(table, byColumn, snapshot, hiddenTables, hiddenColumns) : NoFormulas;

        return new ExportTable(sheet.Code, table.Code, columns, keys.Select(k => (k, values[k])).ToList(), formulas);
    }

    /// <summary>
    /// Сирий вираз (без трансляції) для кожної формульної колонки: код колонки →
    /// <see cref="FormulaDef.Expression"/>.
    /// </summary>
    /// <remarks>
    /// Та сама ідентифікація формульної колонки, що й у
    /// <c>ExcelExporter.WriteFormulas</c>: прив'язка через <c>ColumnDefId</c>, а не
    /// <c>ColumnDef.DataType</c>. ⚠ Ідентичність формули — колонка, не текст
    /// (<c>FormulaDef.SetExpression</c>), тому на <c>Column</c>-область стабільно
    /// припадає щонайбільше один запис; коли на ту саму колонку ще накладається
    /// рідкісний <c>Row</c>/<c>Cell</c>-запис, беремо <c>Column</c>-область як
    /// пріоритетну, інакше — найменший <c>Id</c>. Це те саме спрощення «одна
    /// формула на колонку», яке вже мовчки робить <c>ExcelExporter</c>, записуючи
    /// формулу лише в перший рядок для не-<c>Row</c> області.
    /// </remarks>
    private Dictionary<string, string> ColumnFormulas(
        TableDef table, Dictionary<int, ColumnDef> byColumn, TemplateVersionSnapshot snapshot,
        IReadOnlyCollection<int> hiddenTables, IReadOnlyCollection<int>? hiddenColumns)
    {
        // ⛔ ФВ-6.6: вираз називає інші колонки, таблиці й аркуші — віддається, лише коли читач бачить
        // КОЖНЕ з них (ColumnExpressionVisibility, те саме правило, що й ColumnDto.Expression).
        // Закрито за замовчуванням: розбір не вдався, залежність невідома, рушія нема — формули нема
        // у файлі (як у колонки без формули). Без жодної межі (завдання до S6 чи читач бачить усе)
        // приховувати нічого — вираз віддається як є, рушій не потрібен.
        var restricted = hiddenTables.Count > 0 || hiddenColumns is { Count: > 0 };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in table.Formulas
                     // ⚠ D1: формула КОМІРКИ (Cell) — не формула колонки; без цього фільтра
                     // перша комірочна формула стала б «формулою колонки» всієї колонки в CSV.
                     .Where(f => !f.IsDeleted && f.Scope != FormulaScope.Cell
                                 && f.ColumnDefId is { } id && byColumn.ContainsKey(id))
                     .GroupBy(f => f.ColumnDefId!.Value))
        {
            var chosen = group
                .OrderBy(f => f.Scope == FormulaScope.Column ? 0 : 1)
                .ThenBy(f => f.Id)
                .First();
            var expression = restricted
                ? ColumnExpressionVisibility.Visible(
                    chosen, table, group.Key, snapshot,
                    id => !hiddenTables.Contains(id), id => hiddenColumns?.Contains(id) != true, formulaEngine)
                : chosen.Expression;
            if (expression is not null)
            {
                result[byColumn[group.Key].Code] = expression;
            }
        }

        return result;
    }

    /// <summary>Ім'я файлу шапки в архіві CSV: нульовий номер ставить його перед таблицями.</summary>
    internal const string HeaderCsvName = "000-header.csv";

    /// <summary>Name of the file that says which approved months don't have a column of the tables.</summary>
    internal const string LateColumnsCsvName = "000-columns-added-after-approval.csv";

    /// <summary>The columns added after an approval, a line for each; <c>null</c> - there are none.</summary>
    /// <param name="tables">Tables of the file.</param>
    /// <param name="periodKind">Kind of the periods of the project; <c>null</c> - not known.</param>
    internal static string? LateColumnsCsv(IReadOnlyList<ExportTable> tables, string? periodKind)
    {
        var lines = tables
            .SelectMany(t => t.Columns
                .Where(c => t.ApprovedMonthsWithout.ContainsKey(c.Code))
                .Select(c => CsvFormat.Row(
                    t.Sheet, t.Table, c.Code,
                    string.Join(", ", t.ApprovedMonthsWithout[c.Code].Select(m => HeaderSheetLayout.PeriodLabel(m, periodKind))))))
            .ToList();
        return lines.Count == 0 ? null : string.Concat(lines.Prepend(CsvFormat.Row("sheet", "table", "column", "approvedMonthsWithout")));
    }

    /// <summary>Name of the file with the notes about rows, columns and numbers of the tables.</summary>
    internal const string NotesCsvName = "000-notes.csv";

    /// <summary>
    /// What the page says besides the values, a line for each: about a column (no row key), about a row (no column) or about a number;
    /// <c>null</c> - there is nothing to say. The tables themselves stay as they are for whoever reads them by the codes of their columns.
    /// </summary>
    internal static string? NotesCsv(IReadOnlyList<ExportTable> tables, ExportMarkTexts texts)
    {
        var text = new StringBuilder();
        foreach (var t in tables.Where(t => !t.Marks.IsEmpty))
        {
            void Add(string? rowKey, string? column, string note) => text.Append(CsvFormat.Row(
                t.Sheet, t.PeriodKey is { } month ? $"{t.Table} ({HeaderSheetLayout.PeriodLabel(month, null)})" : t.Table, rowKey, column, note));
            foreach (var column in t.Columns.Where(c => t.Marks.OutOfDate.Contains(c.Id)))
            {
                Add(null, column.Code, texts.OutOfDate);
            }

            foreach (var (key, _) in t.Rows)
            {
                if (t.Marks.LateRows.Contains(key))
                {
                    Add(key, null, texts.LateRow);
                }

                foreach (var column in t.Columns.Where(c => t.Marks.Typed.Contains((key, c.Id))))
                {
                    Add(key, column.Code, texts.Typed);
                }

                foreach (var column in t.Columns.Where(c => t.Marks.Divided.Contains((key, c.Id))))
                {
                    Add(key, column.Code, texts.Divided);
                }
            }
        }

        return text.Length == 0 ? null : CsvFormat.Row("sheet", "table", RowKeyHeader, "column", "note") + text;
    }

    /// <summary>Шапка як CSV: <c>code,label,value</c>, по рядку на поле.</summary>
    internal static string HeaderCsv(IReadOnlyList<HeaderExportRow> header)
    {
        var text = new StringBuilder();
        text.Append(CsvFormat.Row("code", "label", "value"));
        foreach (var row in header)
        {
            // ⚠ Число — як є, текст — із захистом від формул (як у таблицях вище).
            text.Append(CsvFormat.Field(row.Code)).Append(',').Append(CsvFormat.Field(row.Label)).Append(',')
                .Append(row.IsNumeric ? row.Text : CsvFormat.Field(row.Text)).Append(CsvFormat.NewLine);
        }

        return text.ToString();
    }

    private static byte[] Zip(List<ExportTable> tables, IReadOnlyList<HeaderExportRow> header, ExportMarkTexts texts, string? periodKind)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Без полів шапки в шаблоні файлу шапки немає — архів лишається таким, яким був.
            if (header.Count > 0)
            {
                var entry = zip.CreateEntry(HeaderCsvName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                writer.Write(HeaderCsv(header));
            }

            if (LateColumnsCsv(tables, periodKind) is { } lateColumns)
            {
                var entry = zip.CreateEntry(LateColumnsCsvName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                writer.Write(lateColumns);
            }

            if (NotesCsv(tables, texts) is { } notes)
            {
                var entry = zip.CreateEntry(NotesCsvName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                writer.Write(notes);
            }

            // F337: the months of one table are one file, with the month in front of every row.
            var files = tables.GroupBy(t => (t.Sheet, t.Table)).ToList();
            for (var i = 0; i < files.Count; i++)
            {
                var t = files[i].Key;
                var entry = zip.CreateEntry($"{i + 1:D3}-{t.Sheet}-{t.Table}.csv", CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                writer.Write(Csv([.. files[i]]));
            }
        }

        return buffer.ToArray();
    }

    /// <summary>Одна таблиця як CSV: заголовок — коди колонок, перша колонка — ключ рядка.</summary>
    /// <remarks>
    /// ⚠ Формули (коли просили) — ОКРЕМОЮ секцією після рядків даних, не
    /// додатковою колонкою: вираз — властивість колонки в цілому (метадані), а
    /// не значення рядка, і повторювати той самий текст у кожному рядку означало
    /// б і роздутий файл, і оманливий натяк, що вираз відрізняється по рядках.
    /// Той самий вибір форми, що й для <c>expression</c> у JSON нижче —
    /// властивість опису колонки, не значення рядка.
    /// </remarks>
    internal static string Csv(ExportTable table) => Csv([table]);

    /// <summary>The months of one table as one CSV; an ordinary table is its only one and has no column of the month.</summary>
    /// <remarks>A month on another version of the template may have other columns: the file has those of all its months, by code.</remarks>
    internal static string Csv(IReadOnlyList<ExportTable> months)
    {
        var byMonth = months[0].PeriodKey is not null;
        var columns = months.SelectMany(t => t.Columns).DistinctBy(c => c.Code, StringComparer.Ordinal).ToList();
        var text = new StringBuilder();
        text.Append(CsvFormat.Row([.. byMonth ? new[] { PeriodHeader } : Array.Empty<string>(), RowKeyHeader, .. columns.Select(c => c.Code)]));
        foreach (var (table, (key, values)) in months.SelectMany(t => t.Rows.Select(r => (t, r))))
        {
            if (table.PeriodKey is { } month)
            {
                text.Append(HeaderSheetLayout.PeriodLabel(month, null)).Append(',');
            }

            text.Append(CsvFormat.Field(key));
            foreach (var column in columns)
            {
                var value = values.GetValueOrDefault(column.Code);

                // ⚠ Число пишеться як є: захист від формул дописав би «'» до «-5»
                // і зіпсував би від'ємне число. Число в інваріантній культурі
                // формулою бути не може.
                // Текстовий результат Formula/Calculated не парситься як число — іде через захист поля.
                // ⛔ CNT-5 (аудит 2026-12): лише СТРОГИЙ інваріантний запис (знак, цифри, крапка — рівно те, що дає
                // `Number`). `NumberStyles.Number` приймав розряди й пробіли по краях: текстовий результат формули
                // «1,000» ішов сирим і зсував колонки, «7\r\n» рвав рядок файлу.
                var raw = IsNumeric(column)
                    && (value is null || decimal.TryParse(
                        value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _));
                text.Append(',').Append(raw ? value : CsvFormat.Field(value));
            }

            text.Append(CsvFormat.NewLine);
        }

        var formulas = months.FirstOrDefault(t => t.ColumnFormulas.Count > 0)?.ColumnFormulas ?? NoFormulas;
        if (formulas.Count > 0)
        {
            text.Append(CsvFormat.NewLine);
            text.Append(CsvFormat.Row("formulas"));
            text.Append(CsvFormat.Row("column", "expression"));
            foreach (var column in columns)
            {
                if (formulas.TryGetValue(column.Code, out var expression))
                {
                    // ⚠ CsvFormat.Field і тут знешкоджує вираз від CSV-injection:
                    // вираз редактора може легально починатися з символів,
                    // з яких Excel будує іменем формулу (наприклад `-`, `+`).
                    text.Append(CsvFormat.Row(column.Code, expression));
                }
            }
        }

        return text.ToString();
    }

    private static byte[] Json(
        long documentId, int periodKey, int templateVersionId, List<ExportTable> tables,
        IReadOnlyList<HeaderExportRow> header)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("documentId", documentId);
            w.WriteNumber("periodKey", periodKey);
            w.WriteNumber("templateVersionId", templateVersionId);

            // A2-12: окрема властивість — наявних споживачів не зачіпає. Значення
            // рядком (або null для порожнього поля), як усі значення вивантаження.
            w.WriteStartArray("header");
            foreach (var row in header)
            {
                w.WriteStartObject();
                w.WriteString("code", row.Code);
                w.WriteString("label", row.Label);
                if (row.Text is { } text)
                {
                    w.WriteString("value", text);
                }
                else
                {
                    w.WriteNull("value");
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("tables");
            foreach (var t in tables)
            {
                w.WriteStartObject();
                w.WriteString("sheet", t.Sheet);
                w.WriteString("table", t.Table);

                // F337: only a table with other rows in every month; there is one object for each of its months.
                if (t.PeriodKey is { } month)
                {
                    w.WriteNumber("periodKey", month);
                }

                w.WriteStartArray("columns");
                foreach (var c in t.Columns)
                {
                    w.WriteStartObject();
                    w.WriteString("code", c.Code);
                    w.WriteString("dataType", c.DataType.ToString());
                    WriteNullable(w, "scale", c.Scale);
                    WriteNullable(w, "unitId", c.UnitId);

                    // ⚠ Поле лише для формульних колонок: коли просили формули,
                    // але в колонки їх нема, чи не просили зовсім — ключа
                    // "expression" в об'єкті немає взагалі (не null), щоб
                    // includeFormulas=false лишався побайтно тим самим виводом,
                    // що й до ФВ-4.2.
                    if (t.ColumnFormulas.TryGetValue(c.Code, out var expression))
                    {
                        w.WriteString("expression", expression);
                    }

                    // Only where there is something to say, as with the expression.
                    if (t.ApprovedMonthsWithout.TryGetValue(c.Code, out var without))
                    {
                        w.WriteStartArray("approvedMonthsWithout");
                        foreach (var approved in without)
                        {
                            w.WriteNumberValue(approved);
                        }

                        w.WriteEndArray();
                    }

                    if (t.Marks.OutOfDate.Contains(c.Id))
                    {
                        w.WriteBoolean("outOfDate", true);
                    }

                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteStartArray("rows");
                foreach (var (key, values) in t.Rows)
                {
                    w.WriteStartObject();
                    w.WriteString("rowKey", key);
                    w.WriteStartObject("values");

                    // ⚠ Усі значення — рядками, як decimal у всьому API (`D-30`).
                    foreach (var c in t.Columns)
                    {
                        if (values.TryGetValue(c.Code, out var v))
                        {
                            w.WriteString(c.Code, v);
                        }
                    }

                    w.WriteEndObject();
                    if (t.Marks.LateRows.Contains(key))
                    {
                        w.WriteBoolean("addedAfterApproval", true);
                    }

                    WriteCodes(w, "typedOverFormula", t.Columns, t.Marks.Typed, key);
                    WriteCodes(w, "divided", t.Columns, t.Marks.Divided, key);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The marked columns of a row, only where there are some.</summary>
    private static void WriteCodes(
        Utf8JsonWriter w, string name, IReadOnlyList<ColumnDef> columns, IReadOnlySet<(string RowKey, int ColumnDefId)> marked, string rowKey)
    {
        var codes = marked.Count == 0 ? [] : columns.Where(c => marked.Contains((rowKey, c.Id))).Select(c => c.Code).ToList();
        if (codes.Count == 0)
        {
            return;
        }

        w.WriteStartArray(name);
        foreach (var code in codes)
        {
            w.WriteStringValue(code);
        }

        w.WriteEndArray();
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, int? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, string>>> LookupsAsync(
        TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyDictionary<long, string>>();
        foreach (var registryId in snapshot.ColumnsById.Values
                     .Where(c => !c.IsDeleted && c.LookupRegistryDefId is not null)
                     .Select(c => c.LookupRegistryDefId!.Value)
                     .Distinct())
        {
            // Permits PRMG: ціль-група - записи реєстрів-членів, підпис «номер — тип»; решта - код запису, як раніше.
            var entries = await Permits.Groups.LookupTargetEntries.ListAsync(registries, groups, registryId, ct).ConfigureAwait(false);
            result[registryId] = entries.GroupBy(e => e.Entry.Id)
                .ToDictionary(g => g.Key, g => Permits.Groups.LookupTargetEntries.Label(g.First().Entry.Code, g.First().TypeCode));
        }

        return result;
    }
}

/// <summary>Одна таблиця вивантаження.</summary>
/// <param name="Sheet">Код аркуша.</param>
/// <param name="Table">Код таблиці.</param>
/// <param name="Columns">Видимі колонки за порядком.</param>
/// <param name="Rows">Рядки: ключ і значення за кодом колонки.</param>
/// <param name="ColumnFormulas">
/// Код колонки → сирий вираз (ФВ-4.2); порожньо, коли формул не просили чи їх
/// нема.
/// </param>
internal sealed record ExportTable(
    string Sheet, string Table, IReadOnlyList<ColumnDef> Columns,
    IReadOnlyList<(string Key, Dictionary<string, string> Values)> Rows,
    IReadOnlyDictionary<string, string> ColumnFormulas)
{
    /// <summary>Column code to the approved months that don't have the column, as far as the reader may know them.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> ApprovedMonthsWithout { get; init; } =
        new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);

    /// <summary>Month of the rows of a table that has its own rows in every month; <c>null</c> - an ordinary table.</summary>
    public int? PeriodKey { get; init; }

    /// <summary>What the page says about this table besides its values.</summary>
    public ExportTableMarks Marks { get; init; } = ExportTableMarks.None;
}

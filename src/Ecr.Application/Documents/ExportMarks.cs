// src/Ecr.Application/Documents/ExportMarks.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Permits.History;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>A cell of an exported table.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnDefId">Column.</param>
public readonly record struct ExportCell(long TableInstanceId, string RowKey, int ColumnDefId);

/// <summary>What the page says about numbers besides their value; the files of a document say the same (Excel, CSV, JSON).</summary>
public sealed record ExportMarks
{
    /// <summary>Nothing to say.</summary>
    public static ExportMarks None { get; } = new();

    /// <summary>Numbers typed over a formula.</summary>
    public IReadOnlySet<ExportCell> Typed { get; init; } = new HashSet<ExportCell>();

    /// <summary>Numbers divided between permits.</summary>
    public IReadOnlySet<ExportCell> Divided { get; init; } = new HashSet<ExportCell>();

    /// <summary>Rows the sums of the approved period of the file leave out.</summary>
    public IReadOnlySet<(long TableInstanceId, string RowKey)> LateRows { get; init; } = new HashSet<(long, string)>();

    /// <summary>Columns with results older than their inputs.</summary>
    public IReadOnlySet<(long TableInstanceId, int ColumnDefId)> OutOfDate { get; init; } = new HashSet<(long, int)>();

    /// <summary>The words of the marks, in the language of the file.</summary>
    public ExportMarkTexts Texts { get; init; } = ExportMarkTexts.Default;

    /// <summary>No mark at all.</summary>
    public bool IsEmpty => Typed.Count == 0 && Divided.Count == 0 && LateRows.Count == 0 && OutOfDate.Count == 0;
}

/// <summary>The marks of one table of the data files.</summary>
internal sealed record ExportTableMarks(
    IReadOnlySet<(string RowKey, int ColumnDefId)> Typed, IReadOnlySet<(string RowKey, int ColumnDefId)> Divided,
    IReadOnlySet<string> LateRows, IReadOnlySet<int> OutOfDate)
{
    /// <summary>A table without marks.</summary>
    public static ExportTableMarks None { get; } = new(
        new HashSet<(string, int)>(), new HashSet<(string, int)>(), new HashSet<string>(StringComparer.Ordinal), new HashSet<int>());

    /// <summary>Nothing to say about the table.</summary>
    public bool IsEmpty => Typed.Count == 0 && Divided.Count == 0 && LateRows.Count == 0 && OutOfDate.Count == 0;

    /// <summary>The marks of a file by table instance; one without marks is not here.</summary>
    public static IReadOnlyDictionary<long, ExportTableMarks> ByInstance(ExportMarks marks)
    {
        var typed = marks.Typed.ToLookup(c => c.TableInstanceId, c => (c.RowKey, c.ColumnDefId));
        var divided = marks.Divided.ToLookup(c => c.TableInstanceId, c => (c.RowKey, c.ColumnDefId));
        var rows = marks.LateRows.ToLookup(r => r.TableInstanceId, r => r.RowKey);
        var columns = marks.OutOfDate.ToLookup(c => c.TableInstanceId, c => c.ColumnDefId);
        return typed.Select(g => g.Key).Concat(divided.Select(g => g.Key)).Concat(rows.Select(g => g.Key)).Concat(columns.Select(g => g.Key)).Distinct()
            .ToDictionary(i => i, i => new ExportTableMarks(
                typed[i].ToHashSet(), divided[i].ToHashSet(), rows[i].ToHashSet(StringComparer.Ordinal), columns[i].ToHashSet()));
    }
}

/// <summary>The words of the marks.</summary>
/// <param name="Typed">Next to a number typed over a formula.</param>
/// <param name="Divided">Next to a divided number.</param>
/// <param name="LateRow">Next to a row added after the approval.</param>
/// <param name="OutOfDate">In the header of a column with old results.</param>
public sealed record ExportMarkTexts(string Typed, string Divided, string LateRow, string OutOfDate)
{
    /// <summary>Keys of the catalog, in the order of the texts.</summary>
    private const string TypedKey = "export.mark.typedOverFormula", DividedKey = "export.mark.divided",
        LateRowKey = "export.mark.rowAfterApproval", OutOfDateKey = "calcResults.month.outOfDate";

    /// <summary>The texts without a catalog.</summary>
    public static ExportMarkTexts Default { get; } = new(
        "This number was typed over the formula. The formula does not calculate this cell.",
        "This number is divided between permits. Change it in the document, where its parts are.",
        "This row was added after the period of this file was approved, so the sums of that period leave it out. To count it, return the period to work, "
        + "then approve it again.",
        "out of date");

    /// <summary>The texts in a language.</summary>
    /// <param name="catalog">Catalog; <c>null</c> - only in tests.</param>
    /// <param name="language">Language of the file.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ExportMarkTexts> ReadAsync(IUiStringCatalog? catalog, string? language, CancellationToken ct)
    {
        if (catalog is null
            || (await catalog.GetAsync(string.IsNullOrWhiteSpace(language) ? "en" : language, ct).ConfigureAwait(false))?.Strings is not { } strings)
        {
            return Default;
        }

        string Of(string key, string fallback)
            => strings.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) && text != key ? text : fallback;
        return new ExportMarkTexts(
            Of(TypedKey, Default.Typed), Of(DividedKey, Default.Divided), Of(LateRowKey, Default.LateRow), Of(OutOfDateKey, Default.OutOfDate));
    }
}

/// <summary>What a file holds and who reads it.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="Period">Period of the file.</param>
/// <param name="Snapshot">Template version of the period.</param>
/// <param name="Instances">Exported table instances.</param>
/// <param name="RowIds">Their rows.</param>
/// <param name="Cells">Their cells as they are stored: without the defaults and the results the file adds.</param>
public sealed record ExportContent(
    long DocumentId, PeriodKey Period, TemplateVersionSnapshot Snapshot, IReadOnlyList<TableInstanceRef> Instances,
    IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds, IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> Cells)
{
    /// <summary>Columns the reader does not see.</summary>
    public IReadOnlyCollection<int> HiddenColumns { get; init; } = [];

    /// <summary>The reader sees the whole document, so may be told that its results are out of date (<see cref="ExcelExportOptions.TellsOutOfDate"/>).</summary>
    public bool TellsOutOfDate { get; init; }

    /// <summary>Language of the marks.</summary>
    public string? Language { get; init; }
}

/// <summary>Reads the marks of a file. The number of commands does not depend on the number of tables, rows and cells.</summary>
/// <param name="rowStore">Rows.</param>
/// <param name="monthRouter">Which month keeps a column.</param>
/// <param name="permitHistory">Parts of divided numbers.</param>
/// <param name="permitTargets">Which columns hold a permit.</param>
/// <param name="periods">Calendar.</param>
/// <param name="methodologies">Runs of the months.</param>
/// <param name="catalog">Texts.</param>
public sealed class ExportMarksReader(
    IRowStore rowStore,
    IMonthColumnRouter? monthRouter = null,
    IPermitHistoryStore? permitHistory = null,
    IPermitRegistryIndex? permitTargets = null,
    IPeriodStore? periods = null,
    IMethodologyStore? methodologies = null,
    IUiStringCatalog? catalog = null)
{
    /// <summary>The marks of a file.</summary>
    /// <param name="content">What the file holds.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ExportMarks> ReadAsync(ExportContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);

        var marks = new ExportMarks
        {
            Typed = TypedOverFormula(content),
            Divided = await DividedAsync(content, ct).ConfigureAwait(false),
            LateRows = await LateRowsAsync(content, ct).ConfigureAwait(false),
            OutOfDate = await OutOfDateAsync(content, ct).ConfigureAwait(false),
        };
        return marks.IsEmpty
            ? ExportMarks.None
            : marks with { Texts = await ExportMarkTexts.ReadAsync(catalog, content.Language, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// The cells that stand in the place of a formula and hold a number it did not give. A stored result says that it was calculated, wherever the
    /// month keeps it, in the archive too, so nothing more is read.
    /// </summary>
    /// <param name="content">What the file holds.</param>
    public static IReadOnlySet<ExportCell> TypedOverFormula(ExportContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var typed = new HashSet<ExportCell>();
        var rowKeys = new FormulaRowKeys();
        foreach (var (table, instance) in TablesOf(content))
        {
            var formulas = table.Formulas.Where(f => !f.IsDeleted).ToList();
            var entered = formulas.Count == 0
                ? []
                : (content.Cells.GetValueOrDefault(instance.TableInstanceId) ?? []).Where(c => !c.Value.IsCalculated && !c.Value.IsEmpty).ToList();
            if (entered.Count == 0)
            {
                continue;
            }

            var columns = formulas.Where(f => f is { Scope: FormulaScope.Column, ColumnDefId: not null }).Select(f => f.ColumnDefId!.Value).ToHashSet();
            var cells = formulas
                .Where(f => f.Scope != FormulaScope.Column && f.ColumnDefId is not null)
                .Select(f => (RowKey: rowKeys.Of(table, f), ColumnDefId: f.ColumnDefId!.Value))
                .ToHashSet();
            var ofRows = FormulaOutputs.TotalsOfRows(table);
            var keyOf = KeysById(content, instance);
            foreach (var address in entered.Select(c => c.Address))
            {
                if (keyOf.TryGetValue(address.TableRowId, out var key)
                    && (columns.Contains(address.ColumnDefId) || cells.Contains((key, address.ColumnDefId)) || ofRows(key, address.ColumnDefId)))
                {
                    typed.Add(new ExportCell(instance.TableInstanceId, key, address.ColumnDefId));
                }
            }
        }

        return typed;
    }

    private static IEnumerable<(TableDef Table, TableInstanceRef Instance)> TablesOf(ExportContent content)
    {
        var tables = content.Snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToDictionary(t => t.Id);
        return content.Instances.Where(i => tables.ContainsKey(i.TableDefId)).Select(i => (tables[i.TableDefId], i));
    }

    private static Dictionary<long, string> KeysById(ExportContent content, TableInstanceRef instance)
        => (content.RowIds.GetValueOrDefault(instance.TableInstanceId) ?? new Dictionary<string, long>()).ToDictionary(r => r.Value, r => r.Key);

    /// <summary>One command where the document has no parts; the calendar only for a year sheet that has some.</summary>
    private async Task<IReadOnlySet<ExportCell>> DividedAsync(ExportContent content, CancellationToken ct)
    {
        var divided = new HashSet<ExportCell>();
        if (permitHistory is null || content.Instances.Count == 0)
        {
            return divided;
        }

        // The parts of a month column are kept under its month, those of another number of a year sheet under the month of its row.
        var tables = TablesOf(content).ToList();
        var monthOf = tables.DistinctBy(t => t.Table.Id)
            .SelectMany(t => PermitMonthCoverage.MonthColumns(t.Table))
            .ToDictionary(c => c.Id, c => (content.Period.Year * 100) + c.MonthNumber!.Value);
        var keys = monthOf.Count > 0 || content.Snapshot.YearLayout
            ? Enumerable.Range((content.Period.Year * 100) + 1, 12).Append(content.Period.Value).Distinct().ToList()
            : [content.Period.Value];
        var parts = ((await permitHistory.PartsAsync(content.DocumentId, keys, ct).ConfigureAwait(false)) ?? [])
            .Where(p => p.ValueNumeric is not null)
            .Select(p => (p.TableDefId, p.SheetCopyId, p.RowKey, p.ColumnDefId, p.PeriodKeyValue))
            .ToHashSet();
        if (parts.Count == 0)
        {
            return divided;
        }

        YearNumbers? yearNumbers = null;
        if (content.Snapshot.YearLayout && periods is not null && parts.Any(p => !monthOf.ContainsKey(p.ColumnDefId)))
        {
            var bounds = await periods.FindPeriodBoundsAsync(content.DocumentId, content.Period.Value, ct).ConfigureAwait(false);
            yearNumbers = await YearNumbers.ReadAsync(periods, content.Snapshot, content.DocumentId, content.Period, bounds, ct).ConfigureAwait(false);
        }

        // Whoever may not see the permits of a table is not told that they divide its numbers.
        Func<int, bool> isPermit = content.HiddenColumns.Count == 0 || permitTargets is null
            ? _ => false
            : await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
        var partsOf = parts.ToLookup(p => (p.TableDefId, p.SheetCopyId));
        foreach (var (table, instance) in tables)
        {
            if (table.Columns.Any(c => !c.IsDeleted && c.LookupRegistryDefId is { } r && content.HiddenColumns.Contains(c.Id) && isPermit(r)))
            {
                continue;
            }

            var rows = content.RowIds.GetValueOrDefault(instance.TableInstanceId) ?? new Dictionary<string, long>();
            foreach (var part in partsOf[(table.Id, instance.SheetCopyId)])
            {
                var month = monthOf.TryGetValue(part.ColumnDefId, out var ofColumn)
                    ? ofColumn
                    : yearNumbers?.MonthOf(table, instance.SheetCopyId, part.RowKey) ?? content.Period.Value;
                if (part.PeriodKeyValue == month && rows.ContainsKey(part.RowKey))
                {
                    divided.Add(new ExportCell(instance.TableInstanceId, part.RowKey, part.ColumnDefId));
                }
            }
        }

        return divided;
    }

    /// <summary>The late rows the page of the year marks (F13); a page of one month does not show them at all.</summary>
    private async Task<IReadOnlySet<(long, string)>> LateRowsAsync(ExportContent content, CancellationToken ct)
    {
        var late = new HashSet<(long, string)>();
        if (!content.Snapshot.YearLayout || monthRouter is not { Enabled: true })
        {
            return late;
        }

        var instances = TablesOf(content)
            .Where(t => t.Instance.SheetCopyId is null && t.Instance.HasApprovedSheet != false && monthRouter.AppliesToTable(t.Table))
            .Select(t => t.Instance)
            .ToList();
        var ids = await LateRows.NotCountedAsync(rowStore, [.. instances.Select(i => i.TableInstanceId)], content.Period, ct).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return late;
        }

        foreach (var instance in instances)
        {
            foreach (var (key, id) in content.RowIds.GetValueOrDefault(instance.TableInstanceId) ?? new Dictionary<string, long>())
            {
                if (ids.Contains(id))
                {
                    late.Add((instance.TableInstanceId, key));
                }
            }
        }

        return late;
    }

    /// <summary>The columns with results of methodologies whose month was changed after its run: the months of the year view (<c>outOfDate</c>).</summary>
    private async Task<IReadOnlySet<(long, int)>> OutOfDateAsync(ExportContent content, CancellationToken ct)
    {
        var old = new HashSet<(long, int)>();
        if (!content.TellsOutOfDate || methodologies is null)
        {
            return old;
        }

        var months = new Dictionary<(long Instance, int Column), int>();
        foreach (var (table, instance) in TablesOf(content))
        {
            var columns = table.Columns.Where(c => !c.IsDeleted && c.DataType == CellDataType.Calculated).Select(c => c.Id).ToHashSet();
            if (columns.Count > 0)
            {
                var owners = await CalculatedOwnerRouting
                    .OwnerPeriodsAsync(monthRouter, content.DocumentId, instance, table, columns, ct).ConfigureAwait(false);
                foreach (var column in columns)
                {
                    months[(instance.TableInstanceId, column)] = owners?.GetValueOrDefault(column, content.Period.Value) ?? content.Period.Value;
                }
            }

            // A calculated row holds the results of the months in their columns, each from the run of the month that keeps the column.
            var ofMonths = MonthRowResultOverlay.MonthColumns(table).Values.ToHashSet();
            if (ofMonths.Count > 0 && MonthColumnCalculatedRows.KeysOf(table).Count > 0)
            {
                var owners = await OwnersOfMonthsAsync(content, table, instance, ct).ConfigureAwait(false);
                foreach (var column in ofMonths)
                {
                    months[(instance.TableInstanceId, column)] = owners.GetValueOrDefault(column, content.Period.Value);
                }
            }
        }

        if (months.Count == 0)
        {
            return old;
        }

        var asked = months.Values.Distinct().Order().ToList();
        var freshness = await SheetMonthState
            .FreshnessManyAsync(methodologies, content.DocumentId, asked, tableDefIds: null, ct).ConfigureAwait(false);
        var stale = asked.Where(m => freshness?.GetValueOrDefault(m)?.IsStale == true).ToHashSet();
        old.UnionWith(months.Where(m => stale.Contains(m.Value)).Select(m => m.Key));
        return old;
    }

    /// <summary>The month that keeps a column, by <see cref="MonthRowResultOverlay"/>; a column that is not here belongs to the period of the file.</summary>
    private async Task<IReadOnlyDictionary<int, int>> OwnersOfMonthsAsync(
        ExportContent content, TableDef table, TableInstanceRef instance, CancellationToken ct)
        => monthRouter is { Enabled: true } && instance.SheetCopyId is null && monthRouter.AppliesToTable(table)
           && await monthRouter.GetDocumentAsync(content.DocumentId, content.Period, ct).ConfigureAwait(false) is { } document
            ? (await monthRouter.ForeignColumnsAsync(document, table, content.Period, ct).ConfigureAwait(false))
                .ToDictionary(f => f.Column.Id, f => f.OwnerPeriod.Value)
            : new Dictionary<int, int>();
}

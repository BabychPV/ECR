// src/Ecr.Application/Validation/UnitLimitIssues.cs
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// F82: numbers that the unit of their cell makes impossible (140 vol%, a negative density), for the check of a document and for the
/// submission of a sheet. What is possible is stated once, at the unit (<see cref="Domain.Entities.Units.Unit.MinValue"/>), not in a
/// rule of every column of every template.
/// </summary>
/// <remarks>
/// <para>
/// The unit of a cell is the unit of its column, else of its row (components in rows, months in columns). A cell without a unit, or with
/// a unit without limits, is not checked. Only entered numbers are read, also one a person put in place of a formula: a calculated one is
/// wrong because of the numbers it comes from.
/// </para>
/// <para>
/// Severity: an error in versions made since the limits exist (<see cref="TemplateVersionSnapshot.EnforcesUnitLimits"/>), a warning in
/// older ones. Entry is never refused.
/// </para>
/// <para>
/// Cost: the unit catalogue is read (two small reads, one time for all tables) only when a table has a unit on a column or a row people
/// fill in. The cells and rows come from the reads the caller does anyway; nothing is read per table, row or cell.
/// </para>
/// </remarks>
public sealed class UnitLimitIssues
{
    /// <summary>Rule code of the finding.</summary>
    public const string RuleCode = "UNIT-LIMIT";

    private static readonly UnitLimitIssues Nothing = new(new Dictionary<int, UnitRef>());

    private readonly Dictionary<int, UnitRef> _limited;

    private UnitLimitIssues(Dictionary<int, UnitRef> limited) => _limited = limited;

    /// <summary>Reads the limits when any of the tables has a unit.</summary>
    /// <param name="units">Unit catalogue; <c>null</c> (tests) - nothing is checked.</param>
    /// <param name="tables">Tables that may be checked, with their columns and rows.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<UnitLimitIssues> ForAsync(IUnitCatalog? units, IEnumerable<TableDef> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);

        if (units is null || !tables.Any(t => UnitsOf(t).Any()))
        {
            return Nothing;
        }

        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        return new UnitLimitIssues(catalogue.Units.Values
            .Where(u => u.MinValue is not null || u.MaxValue is not null)
            .ToDictionary(u => u.Id));
    }

    /// <summary>Whether a cell of the table can be outside the limits of its unit: its cells and rows are to be read.</summary>
    /// <param name="table">Table of the version.</param>
    public bool Applies(TableDef table) => _limited.Count > 0 && UnitsOf(table).Any(_limited.ContainsKey);

    /// <summary>The numbers of one table that are outside the limits of their unit.</summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="table">Table.</param>
    /// <param name="cells">Cells of the instance as they are stored, without the defaults of columns.</param>
    /// <param name="rowIds">Rows of the instance: row key to row id.</param>
    /// <param name="foreignColumns">
    /// Columns whose value belongs to another month than the checked one (<see cref="ForeignColumnsAsync"/>): that month finds them, else
    /// one mistake would be counted in every month of the year.
    /// </param>
    /// <param name="language">Language of the text made now; a reader gets it in his own (<see cref="ValidationMessageTemplates.Localize"/>).</param>
    public IReadOnlyList<ValidationMessage> Messages(
        TemplateVersionSnapshot snapshot,
        TableDef table,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlySet<int> foreignColumns,
        string language)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(foreignColumns);

        if (!Applies(table))
        {
            return [];
        }

        var columns = table.Columns.Where(c => IsEntered(table, c) && !foreignColumns.Contains(c.Id)).ToDictionary(c => c.Id);
        var rowKeys = new Dictionary<long, string>(rowIds.Count);
        foreach (var (rowKey, rowId) in rowIds)
        {
            rowKeys[rowId] = rowKey;
        }

        var found = new List<(int Row, int Column, ValidationMessage Message)>();
        foreach (var cell in cells)
        {
            // A row that is not in the list does not belong to the checked month (LateRows).
            if (cell.Value is not { IsEmpty: false, IsCalculated: false, ValueNumeric: { } value }
                || !columns.TryGetValue(cell.Address.ColumnDefId, out var column)
                || !rowKeys.TryGetValue(cell.Address.TableRowId, out var rowKey))
            {
                continue;
            }

            var row = snapshot.RowsByKey.GetValueOrDefault((table.Id, rowKey));
            if ((column.UnitId ?? row?.UnitId) is not { } unitId
                || !_limited.TryGetValue(unitId, out var unit)
                || (!(value < unit.MinValue) && !(value > unit.MaxValue)))
            {
                continue;
            }

            found.Add((
                row?.Ordinal ?? int.MaxValue, column.Ordinal,
                Message(snapshot.EnforcesUnitLimits, table.Id, rowKey, row, column, unit, value, language)));
        }

        return [.. found
            .OrderBy(f => f.Row).ThenBy(f => f.Message.RowKey, StringComparer.Ordinal).ThenBy(f => f.Column)
            .Select(f => f.Message)];
    }

    /// <summary>Columns of the table whose value belongs to another month than the checked one.</summary>
    /// <param name="router">Owner months of columns; <c>null</c> (tests) or off - every column belongs to the checked month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Checked month.</param>
    /// <param name="table">Table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>The router remembers the document and the calendar of the year for the request: the number of tables adds no command.</remarks>
    public static async Task<IReadOnlySet<int>> ForeignColumnsAsync(
        IMonthColumnRouter? router, long documentId, PeriodKey period, TableDef table, CancellationToken ct)
    {
        if (router is not { Enabled: true }
            || !router.AppliesToTable(table)
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return new HashSet<int>();
        }

        var foreign = await router.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false);
        return foreign.Select(f => f.Column.Id).ToHashSet();
    }

    /// <summary>Units of the cells of the table that people fill in.</summary>
    private static IEnumerable<int> UnitsOf(TableDef table)
    {
        var entered = table.IsDeleted ? [] : table.Columns.Where(c => IsEntered(table, c)).ToList();
        var ofColumns = entered.Where(c => c.UnitId is not null).Select(c => c.UnitId!.Value);
        return entered.Exists(c => c.UnitId is null)
            ? ofColumns.Concat(table.Rows.Where(r => !r.IsDeleted && r.UnitId is not null).Select(r => r.UnitId!.Value))
            : ofColumns;
    }

    /// <summary>
    /// Whether people put numbers into the column: a column for numbers, or a formula that lets a person put a number in its place
    /// (<see cref="FormulaDef.AllowManualOverride"/>); its own results are left out as calculated ones.
    /// </summary>
    private static bool IsEntered(TableDef table, ColumnDef column)
        => !column.IsDeleted
           && (column.DataType is CellDataType.Int or CellDataType.Decimal
               || (column.DataType is CellDataType.Formula
                   && table.Formulas.Any(f => !f.IsDeleted && f.AllowManualOverride && f.ColumnDefId == column.Id)));

    private static ValidationMessage Message(
        bool isError, int tableDefId, string rowKey, RowDef? row, ColumnDef column, UnitRef unit, decimal value, string language)
    {
        var key = unit switch
        {
            { MinValue: not null, MaxValue: not null } => ValidationMessageTemplates.UnitOutside,
            { MinValue: not null } => ValidationMessageTemplates.UnitBelow,
            _ => ValidationMessageTemplates.UnitAbove,
        };
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["row"] = rowKey,
            ["column"] = column.Code,
            ["value"] = ValidationMessageTemplates.Num(value),
            ["unit"] = unit.Code,
            ["min"] = ValidationMessageTemplates.Num(unit.MinValue),
            ["max"] = ValidationMessageTemplates.Num(unit.MaxValue),
        };

        // Names in all their languages: the finding is stored now and read later, by people with other languages.
        MessageNames.Store(parameters, "column", column.HeaderL10n);
        if (row is not null)
        {
            MessageNames.Store(parameters, "row", row.LabelL10n);
        }

        if (unit.SymbolL10n is { } symbol)
        {
            MessageNames.Store(parameters, "unit", new LocalizedText(symbol));
        }

        return new ValidationMessage(
            isError ? ValidationSeverity.Error : ValidationSeverity.Warning,
            RuleCode,
            ValidationMessageTemplates.Render(key, language, parameters),
            tableDefId,
            rowKey,
            column.Code,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }
}

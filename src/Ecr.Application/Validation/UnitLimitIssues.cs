// src/Ecr.Application/Validation/UnitLimitIssues.cs
using Ecr.Application.Documents.CellSources;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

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
/// fill in. The cells and rows come from the reads the caller does anyway; nothing is read per table, row or cell. Which cells a source
/// fills in is asked only when a number is found, from the cache of the version.
/// </para>
/// </remarks>
public sealed class UnitLimitIssues
{
    /// <summary>Rule code of the finding.</summary>
    public const string RuleCode = "UNIT-LIMIT";

    /// <summary>
    /// The most findings one check names; the rest is one line with their number (<see cref="More"/>). A table of a thousand rows and two
    /// hundred columns with a wrong unit would give 200,000 texts, made under the lock of the sheet and stored with the check.
    /// </summary>
    public const int MaxFindings = 5000;

    /// <summary>
    /// Parameter of a number that is one for all months of the year (<see cref="UnitLimitScope.IsShared"/>); its value is the sheet. The check
    /// of each month has the finding, a view of the year names and counts it once.
    /// </summary>
    public const string SharedParameter = "sharedByYear";

    /// <summary>Parameter of the line about the numbers that are not named: how many they are.</summary>
    public const string CountParameter = "count";

    private static readonly UnitLimitIssues Nothing = new(new Dictionary<int, UnitRef>(), sources: null);

    private readonly Dictionary<int, UnitRef> _limited;

    private readonly ICellSourceCatalog? _sources;

    private int _listed;

    private int? _cutTableId;

    private UnitLimitIssues(Dictionary<int, UnitRef> limited, ICellSourceCatalog? sources)
    {
        _limited = limited;
        _sources = sources;
    }

    /// <summary>Reads the limits when any of the tables has a unit.</summary>
    /// <param name="units">Unit catalogue; <c>null</c> (tests) - nothing is checked.</param>
    /// <param name="sources">Cells that sources fill in; <c>null</c> (tests) - none.</param>
    /// <param name="tables">Tables that may be checked, with their columns and rows.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<UnitLimitIssues> ForAsync(
        IUnitCatalog? units, ICellSourceCatalog? sources, IEnumerable<TableDef> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);

        if (units is null || !tables.Any(t => UnitsOf(t).Any()))
        {
            return Nothing;
        }

        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        return new UnitLimitIssues(
            catalogue.Units.Values.Where(u => u.MinValue is not null || u.MaxValue is not null).ToDictionary(u => u.Id), sources);
    }

    /// <summary>The sheet of a finding about a number shared by the year; <c>null</c> - any other finding.</summary>
    /// <param name="message">Finding.</param>
    public static int? SharedSheetOf(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return message.Params?.GetValueOrDefault(SharedParameter) is { } sheet
               && int.TryParse(sheet, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }

    /// <summary>How many numbers a finding stands for: the line about the numbers that are not named (<see cref="More"/>) has it, any other is one.</summary>
    /// <param name="message">Finding.</param>
    public static int NumbersOf(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return message.MessageKey == ValidationMessageTemplates.UnitMore
               && int.TryParse(
                   message.Params?.GetValueOrDefault(CountParameter), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var count)
               && count > 0
            ? count
            : 1;
    }

    /// <summary>How many findings of this check are not named because of <see cref="MaxFindings"/>.</summary>
    public int Unlisted { get; private set; }

    /// <summary>Whether a cell of the table can be outside the limits of its unit: its cells and rows are to be read.</summary>
    /// <param name="table">Table of the version.</param>
    public bool Applies(TableDef table) => _limited.Count > 0 && UnitsOf(table).Any(_limited.ContainsKey);

    /// <summary>
    /// The numbers of one table that are outside the limits of their unit, at most <see cref="MaxFindings"/> for all tables of the check.
    /// </summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="table">Table.</param>
    /// <param name="cells">Cells of the instance as they are stored, without the defaults of columns.</param>
    /// <param name="rowIds">Rows of the instance: row key to row id.</param>
    /// <param name="scope">The cells the checked month answers for (<see cref="UnitLimitScope.ForAsync"/>).</param>
    /// <param name="language">Language of the text made now; a reader gets it in his own (<see cref="ValidationMessageTemplates.Localize"/>).</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyList<ValidationMessage>> FindAsync(
        TemplateVersionSnapshot snapshot,
        TableDef table,
        IReadOnlyList<CellRecord> cells,
        IReadOnlyDictionary<string, long> rowIds,
        UnitLimitScope scope,
        string language,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(scope);

        if (!Applies(table))
        {
            return [];
        }

        var columns = table.Columns.Where(c => IsEntered(table, c)).ToDictionary(c => c.Id);
        var rowKeys = new Dictionary<long, string>(rowIds.Count);
        foreach (var (rowKey, rowId) in rowIds)
        {
            rowKeys[rowId] = rowKey;
        }

        var found = new List<Finding>();
        foreach (var cell in cells)
        {
            // A row that is not in the list does not belong to the checked month (LateRows).
            if (cell.Value is not { IsEmpty: false, IsCalculated: false, ValueNumeric: { } value }
                || !columns.TryGetValue(cell.Address.ColumnDefId, out var column)
                || !rowKeys.TryGetValue(cell.Address.TableRowId, out var rowKey)
                || !scope.Includes(snapshot, column, rowKey))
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

            found.Add(new Finding(rowKey, row, column, unit, value, scope.IsShared(snapshot, column, rowKey)));
        }

        if (found.Count == 0)
        {
            return [];
        }

        var room = Math.Min(found.Count, MaxFindings - _listed);
        _listed += room;
        if (found.Count > room)
        {
            Unlisted += found.Count - room;
            _cutTableId ??= table.Id;
        }

        var bound = _sources is null
            ? CellSourceBindingSet.None.ForTable(table.Id)
            : (await _sources.ForVersionAsync(snapshot.TemplateVersionId, ct).ConfigureAwait(false)).ForTable(table.Id);
        return [.. found
            .OrderBy(f => f.Row?.Ordinal ?? int.MaxValue).ThenBy(f => f.RowKey, StringComparer.Ordinal).ThenBy(f => f.Column.Ordinal)
            .Take(room)
            .Select(f => Message(snapshot.EnforcesUnitLimits, table, f, IsLocked(f, bound), language))];
    }

    /// <summary>The line about the findings that are not named; <c>null</c> - all of them are.</summary>
    /// <param name="snapshot">Template version of the tables.</param>
    /// <param name="language">Language of the text made now.</param>
    public ValidationMessage? More(TemplateVersionSnapshot snapshot, string language)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (_cutTableId is not { } tableDefId)
        {
            return null;
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CountParameter] = Unlisted.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return new ValidationMessage(
            snapshot.EnforcesUnitLimits ? ValidationSeverity.Error : ValidationSeverity.Warning,
            RuleCode,
            ValidationMessageTemplates.Render(ValidationMessageTemplates.UnitMore, language, parameters),
            tableDefId,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: ValidationMessageTemplates.UnitMore,
            Params: parameters);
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

    /// <summary>Whether nobody can correct the number in a document: the template closes the cell, or a source fills it in and lets nobody
    /// put a number in its place. Asked of the template, not of the reader: the finding is stored and read by many.</summary>
    private static bool IsLocked(
        Finding found, IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact> bound)
        => found.Column.IsReadOnly || found.Row is { IsReadOnly: true }
           || (bound.TryGetValue((found.RowKey, found.Column.Id), out var source) && !source.AllowManualOverride);

    private static ValidationMessage Message(bool isError, TableDef table, Finding found, bool isLocked, string language)
    {
        var (rowKey, row, column, unit, value, isShared) = found;
        var key = unit switch
        {
            { MinValue: not null, MaxValue: not null } => isLocked ? ValidationMessageTemplates.UnitLockedOutside : ValidationMessageTemplates.UnitOutside,
            { MinValue: not null } => isLocked ? ValidationMessageTemplates.UnitLockedBelow : ValidationMessageTemplates.UnitBelow,
            _ => isLocked ? ValidationMessageTemplates.UnitLockedAbove : ValidationMessageTemplates.UnitAbove,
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

        if (isShared)
        {
            parameters[SharedParameter] = table.SheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Names in all their languages: the finding is stored now and read later, by people with other languages.
        MessageNames.Store(parameters, "column", column.HeaderL10n);
        if (row is not null)
        {
            MessageNames.Store(parameters, "row", row.LabelL10n);
        }

        MessageNames.Store(parameters, "unit", Units.UnitSymbolText.Of(unit));

        return new ValidationMessage(
            isError ? ValidationSeverity.Error : ValidationSeverity.Warning,
            RuleCode,
            ValidationMessageTemplates.Render(key, language, parameters),
            table.Id,
            rowKey,
            column.Code,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }

    /// <summary>A number outside the limits. A thousand rows can give hundreds of thousands, so no text is made before it is needed.</summary>
    private readonly record struct Finding(string RowKey, RowDef? Row, ColumnDef Column, UnitRef Unit, decimal Value, bool IsShared);
}

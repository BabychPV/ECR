// src/Ecr.Application/Calculations/OutputColumnUnits.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Sources;

namespace Ecr.Application.Calculations;

/// <summary>
/// The unit a result of a methodology is stored in. The page and the reports show the unit of the column, so a result in another unit of the same
/// dimension is converted before it is rounded and stored. Stored numbers are not touched: an approved month keeps what it has.
/// </summary>
public sealed class OutputColumnUnits
{
    /// <summary>Key of <see cref="Warning"/>.</summary>
    public const string NotConnectedKey = "publish.warning.columnOfOtherUnit";

    private const string NoName = "-";

    private const string NotConnectedText =
        "Output {output} ({outputUnit}) is not connected to column {table}.{column} of template version {version}: the column shows {columnUnit}, and "
        + "the number would be wrong there. It was so before this publication, too. Set a matching unit in a new template version, or add an output in "
        + "{columnUnit} to the methodology.";

    private readonly Dictionary<(string Output, int TableDefId), int> _units;
    private readonly Dictionary<int, byte> _dimensions;
    private readonly UnitCatalogSnapshot _catalog;
    private readonly Dictionary<int, string> _codes;

    private OutputColumnUnits(Dictionary<(string Output, int TableDefId), int> units, UnitCatalogSnapshot catalog)
    {
        _units = units;
        _catalog = catalog;
        _codes = catalog.Units.Values.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First().Code);
        _dimensions = catalog.Units.Values.Where(HasDimension).GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First().DimensionId);
    }

    /// <summary>The conversions of a methodology; <c>null</c> - there are none.</summary>
    /// <param name="columns">Columns in another unit than the result, with the other columns of the table that take it.</param>
    /// <param name="catalog">Units.</param>
    public static OutputColumnUnits? Of(IReadOnlyList<OutputColumnUnit>? columns, UnitCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (columns is not { Count: > 0 })
        {
            return null;
        }

        // One number is stored for a row and a result: when its columns in one table differ in unit, it stays as it was calculated.
        // A new pair of this kind is refused (SecondUnitRefusal); the methodology page names the ones from before.
        var units = columns
            .GroupBy(c => (c.OutputCode.ToUpperInvariant(), c.TableDefId))
            .Where(g => g.Select(c => c.UnitId).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().UnitId);
        return units.Count == 0 ? null : new OutputColumnUnits(units, catalog);
    }

    /// <summary>
    /// The unit to store the result in: of the column, if the number can be converted to it. A dimensionless result is not converted: an output "one" is
    /// often meant as per cent already, and nobody can tell. The consistency check names such a pair.
    /// </summary>
    /// <param name="tableDefId">Table of the row; <c>null</c> - a run without a table (a test case, a comparison).</param>
    /// <param name="outputCode">Result.</param>
    /// <param name="unitId">Unit of the result.</param>
    public int UnitFor(int? tableDefId, string outputCode, int unitId)
    {
        ArgumentNullException.ThrowIfNull(outputCode);
        return tableDefId is { } table
               && _units.TryGetValue((outputCode.ToUpperInvariant(), table), out var columnUnitId)
               && _dimensions.TryGetValue(unitId, out var from)
               && _dimensions.TryGetValue(columnUnitId, out var to)
               && from == to
            ? columnUnitId
            : unitId;
    }

    /// <summary>Whether a result in the one unit is converted for a column in the other.</summary>
    /// <param name="outputUnitId">Unit of the result.</param>
    /// <param name="columnUnitId">Unit of the column.</param>
    /// <param name="catalog">Units.</param>
    public static bool AreConverted(int outputUnitId, int columnUnitId, UnitCatalogSnapshot catalog)
        => Named(outputUnitId, catalog) is { } output
           && Named(columnUnitId, catalog) is { } column
           && output.DimensionId == column.DimensionId;

    /// <summary>The number in the other unit; <c>null</c> - it is too large for a number of the program.</summary>
    /// <param name="value">Number.</param>
    /// <param name="fromUnitId">Its unit.</param>
    /// <param name="toUnitId">Unit from <see cref="UnitFor"/>.</param>
    public decimal? Convert(decimal value, int fromUnitId, int toUnitId)
    {
        try
        {
            return BoundaryUnitConversion.Convert(value, fromUnitId, toUnitId, _catalog);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether no number of the result can be a number of the column. A side without a unit or without a dimension says nothing, as in the check of a
    /// script (<see cref="ScriptUnitChecker"/>).
    /// </summary>
    /// <param name="outputUnitId">Unit of the result.</param>
    /// <param name="columnUnitId">Unit of the column.</param>
    /// <param name="catalog">Units.</param>
    public static bool AreOfOtherDimension(int? outputUnitId, int? columnUnitId, UnitCatalogSnapshot catalog)
        => Named(outputUnitId, catalog) is { } output
           && Named(columnUnitId, catalog) is { } column
           && output.DimensionId != column.DimensionId;

    /// <summary>The refusal to connect such a pair.</summary>
    /// <param name="outputCode">Result.</param>
    /// <param name="outputUnitId">Its unit.</param>
    /// <param name="columnCode">Column.</param>
    /// <param name="columnUnitId">Its unit.</param>
    /// <param name="table">Table of the column with its template version.</param>
    /// <param name="catalog">Units.</param>
    public static BusinessRuleException Refusal(
        string outputCode, int? outputUnitId, string columnCode, int? columnUnitId, BoundTable? table, UnitCatalogSnapshot catalog)
    {
        var outputUnit = Named(outputUnitId, catalog)?.Code ?? string.Empty;
        var columnUnit = Named(columnUnitId, catalog)?.Code ?? string.Empty;
        return new BusinessRuleException(
            "ECR-CALC-0422",
            $"Output {outputCode} is in {outputUnit}, column {columnCode} is in {columnUnit}: the units are of different dimensions.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.outputUnitOfOtherDimension",
                ["output"] = outputCode,
                ["outputUnit"] = outputUnit,
                ["column"] = columnCode,
                ["columnUnit"] = columnUnit,
                ["table"] = table?.Code ?? NoName,
                ["version"] = table?.Version.Version ?? NoName,
            });
    }

    /// <summary>
    /// Whether two columns of one table show the same result in different units. One number is stored for a row and a result, so one of the two columns
    /// would show a wrong number. A column without a unit says nothing.
    /// </summary>
    /// <param name="firstUnitId">Unit of a column that takes the result.</param>
    /// <param name="secondUnitId">Unit of another column of the table that takes it.</param>
    public static bool AreTwoUnits(int? firstUnitId, int? secondUnitId)
        => firstUnitId is { } first && secondUnitId is { } second && first != second;

    /// <summary>The refusal to connect the second column.</summary>
    /// <param name="outputCode">Result.</param>
    /// <param name="boundColumnCode">Column that takes the result already.</param>
    /// <param name="boundUnitId">Its unit.</param>
    /// <param name="columnCode">Column to connect.</param>
    /// <param name="columnUnitId">Its unit.</param>
    /// <param name="table">Table of both with its template version.</param>
    /// <param name="catalog">Units.</param>
    public static BusinessRuleException SecondUnitRefusal(
        string outputCode, string boundColumnCode, int? boundUnitId, string columnCode, int? columnUnitId, BoundTable? table,
        UnitCatalogSnapshot catalog)
    {
        var boundUnit = CodeOf(boundUnitId, catalog);
        var columnUnit = CodeOf(columnUnitId, catalog);
        return new BusinessRuleException(
            "ECR-CALC-0422",
            $"Output {outputCode} already goes to column {boundColumnCode} in {boundUnit}; column {columnCode} of the same table is in {columnUnit}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.outputColumnsOfTwoUnits",
                ["output"] = outputCode,
                ["bound"] = boundColumnCode,
                ["boundUnit"] = boundUnit,
                ["column"] = columnCode,
                ["columnUnit"] = columnUnit,
                ["table"] = table?.Code ?? NoName,
                ["version"] = table?.Version.Version ?? NoName,
            });
    }

    /// <summary>
    /// The warning of a publication: a column of a published template has the name of the result but not its unit, as it was before this publication.
    /// </summary>
    /// <param name="strings">Texts of the language of the person; <c>null</c> - English.</param>
    /// <param name="left">Column that was not connected.</param>
    public static string Warning(UiStringCatalog? strings, ColumnLeftForUnit left)
    {
        ArgumentNullException.ThrowIfNull(left);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["output"] = left.OutputCode,
            ["outputUnit"] = left.OutputUnit,
            ["table"] = left.TableCode,
            ["column"] = left.ColumnCode,
            ["columnUnit"] = left.ColumnUnit,
            ["version"] = left.TemplateVersion,
        };
        return UiStringResolver.Format(strings is null ? NotConnectedText : UiStringResolver.Resolve(strings, NotConnectedKey), values);
    }

    /// <summary>Code of a unit, for a step of a calculation.</summary>
    /// <param name="unitId">Unit.</param>
    public string NameOf(int unitId) => _codes.GetValueOrDefault(unitId, NoName);

    /// <summary>Code of a unit.</summary>
    /// <param name="unitId">Unit.</param>
    /// <param name="catalog">Units.</param>
    public static string CodeOf(int? unitId, UnitCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Units.Values.FirstOrDefault(u => u.Id == unitId)?.Code ?? NoName;
    }

    private static bool HasDimension(UnitRef unit)
        => !string.Equals(unit.DimensionCode, ScriptUnitChecker.DimensionlessDimensionCode, StringComparison.Ordinal);

    private static UnitRef? Named(int? unitId, UnitCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return unitId is { } id
            ? catalog.Units.Values.FirstOrDefault(u => u.Id == id && HasDimension(u))
            : null;
    }
}

/// <summary>A column that has the name of a result but not its unit, so a publication leaves it alone.</summary>
/// <param name="OutputCode">Result.</param>
/// <param name="OutputUnit">Its unit.</param>
/// <param name="TableCode">Table.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="ColumnUnit">Unit of the column.</param>
/// <param name="TemplateVersion">Version of the template.</param>
public sealed record ColumnLeftForUnit(
    string OutputCode, string OutputUnit, string TableCode, string ColumnCode, string ColumnUnit, string TemplateVersion);

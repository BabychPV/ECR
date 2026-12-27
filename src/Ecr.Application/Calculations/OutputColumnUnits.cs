// src/Ecr.Application/Calculations/OutputColumnUnits.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;

namespace Ecr.Application.Calculations;

/// <summary>
/// The unit a result of a methodology is stored in. The page and the reports show the unit of the column, so a result in another unit of the same
/// dimension is converted before it is rounded and stored. Stored numbers are not touched: an approved month keeps what it has.
/// </summary>
public sealed class OutputColumnUnits
{
    private readonly Dictionary<(string Output, int TableDefId), int> _units;
    private readonly Dictionary<int, byte> _dimensions;
    private readonly UnitCatalogSnapshot _catalog;

    private OutputColumnUnits(Dictionary<(string Output, int TableDefId), int> units, UnitCatalogSnapshot catalog)
    {
        _units = units;
        _catalog = catalog;
        _dimensions = catalog.Units.Values.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First().DimensionId);
    }

    /// <summary>The conversions of a methodology; <c>null</c> - there are none.</summary>
    /// <param name="columns">Columns in another unit than the result.</param>
    /// <param name="catalog">Units.</param>
    public static OutputColumnUnits? Of(IReadOnlyList<OutputColumnUnit>? columns, UnitCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (columns is not { Count: > 0 })
        {
            return null;
        }

        // One number is stored for a row and a result: when its columns in one table differ in unit, it stays as it was calculated.
        var units = columns
            .GroupBy(c => (c.OutputCode.ToUpperInvariant(), c.TableDefId))
            .Where(g => g.Select(c => c.UnitId).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().UnitId);
        return units.Count == 0 ? null : new OutputColumnUnits(units, catalog);
    }

    /// <summary>The unit to store the result in: of the column, if the number can be converted to it.</summary>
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
    /// <param name="catalog">Units.</param>
    public static BusinessRuleException Refusal(
        string outputCode, int? outputUnitId, string columnCode, int? columnUnitId, UnitCatalogSnapshot catalog)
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
            });
    }

    private static UnitRef? Named(int? unitId, UnitCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return unitId is { } id
            ? catalog.Units.Values.FirstOrDefault(u => u.Id == id
                && !string.Equals(u.DimensionCode, ScriptUnitChecker.DimensionlessDimensionCode, StringComparison.Ordinal))
            : null;
    }
}

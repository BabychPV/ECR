using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>
/// The rows formulas stand in, for a caller that asks about many formulas: the rows of a table are read once, not searched for each formula as
/// in <see cref="FormulaOutputs.RowKeyOf"/>. The answers are the same.
/// </summary>
/// <remarks>For one run over tables that do not change meanwhile; not for keeping.</remarks>
public sealed class FormulaRowKeys
{
    private readonly Dictionary<TableDef, Dictionary<int, string>> _byTable = new(ReferenceEqualityComparer.Instance);

    /// <summary>The key of the row a formula stands in; <c>null</c> - the formula has no row, or it is not in the table.</summary>
    /// <param name="table">Table of the formula.</param>
    /// <param name="formula">Formula.</param>
    public string? Of(TableDef table, FormulaDef formula)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(formula);

        if (formula.RowDefId is not { } rowId)
        {
            return null;
        }

        if (!_byTable.TryGetValue(table, out var keys))
        {
            _byTable[table] = keys = FormulaOutputs.RowKeysOf(table);
        }

        return keys.GetValueOrDefault(rowId);
    }
}

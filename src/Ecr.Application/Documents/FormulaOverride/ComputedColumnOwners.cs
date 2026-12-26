using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.FormulaOverride;

/// <summary>
/// Columns that can have manual marks and whose cells are kept in another month of the year: their marks
/// (<c>doc.CellFormulaOverride</c>) lie there too, next to the values. Calculated columns, and entered ones with cells bound to PI.
/// </summary>
public static class ComputedColumnOwners
{
    private static readonly IReadOnlyDictionary<int, int> None = new Dictionary<int, int>();

    /// <summary>Such a column → the period that owns its cells; empty when the opened month owns all of them.</summary>
    /// <param name="router">The month router; <c>null</c> - nothing is routed.</param>
    /// <param name="projectId">The project of the document.</param>
    /// <param name="table">The table of the opened month, with its columns.</param>
    /// <param name="period">The opened month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="boundColumns">Columns with cells bound to PI; <c>null</c> - only the calculated columns are asked for.</param>
    /// <remarks>
    /// Only the year layout routes calculated columns, and it is the version of the OPENED month that counts: an older month
    /// may still be on another one. The table is of that version. A copy of a sheet keeps every cell in its own month, so the
    /// caller leaves it out.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<int, int>> ForAsync(
        IMonthColumnRouter? router, int projectId, TableDef table, PeriodKey period, CancellationToken ct,
        IReadOnlySet<int>? boundColumns = null)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (router is not { Enabled: true })
        {
            return None;
        }

        var foreign = await router.ForeignColumnsOfTableAsync(projectId, table, period, ct).ConfigureAwait(false);
        return foreign
            .Where(f => f.OwnerComputes || boundColumns?.Contains(f.Column.Id) == true)
            .ToDictionary(f => f.Column.Id, f => f.OwnerPeriod.Value);
    }
}

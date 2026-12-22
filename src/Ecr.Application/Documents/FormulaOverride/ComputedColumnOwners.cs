using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.FormulaOverride;

/// <summary>
/// Calculated columns whose cells are kept in another month of the year: their manual marks
/// (<c>doc.CellFormulaOverride</c>) lie there too, next to the values.
/// </summary>
public static class ComputedColumnOwners
{
    private static readonly IReadOnlyDictionary<int, int> None = new Dictionary<int, int>();

    /// <summary>Calculated column → the period that owns its cells; empty when the opened month owns all of them.</summary>
    /// <param name="router">The month router; <c>null</c> - nothing is routed.</param>
    /// <param name="document">The document with the template version of the opened month.</param>
    /// <param name="table">The table with its columns.</param>
    /// <param name="period">The opened month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// Only a version with the year layout routes calculated columns. Its calendar is read once per request (the router keeps
    /// it); a copy of a sheet is not routed at all, the caller leaves it out.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<int, int>> ForAsync(
        IMonthColumnRouter? router, MonthRoutingDocument document, TableDef table, PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(table);

        if (router is not { Enabled: true }
            || !router.RoutesComputedVersion(document.TemplateVersionId)
            || !router.AppliesToTable(table))
        {
            return None;
        }

        var foreign = await router.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false);
        return foreign.Where(f => f.Column.IsComputed).ToDictionary(f => f.Column.Id, f => f.OwnerPeriod.Value);
    }
}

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
    /// <param name="documentId">The document.</param>
    /// <param name="table">The table with its columns.</param>
    /// <param name="period">The opened month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// Only a version with the year layout routes calculated columns, and it is the version of the OPENED month that counts: an
    /// older month may still be on another one. The document and the calendar are read once per request (the router keeps them).
    /// A copy of a sheet keeps every cell in its own month, so the caller leaves it out.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<int, int>> ForAsync(
        IMonthColumnRouter? router, long documentId, TableDef table, PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);

        return router is { Enabled: true }
               && router.AppliesToTable(table)
               && await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is { } document
            ? await ForAsync(router, document, table, period, ct).ConfigureAwait(false)
            : None;
    }

    /// <summary>The same for a document the router has already given (<see cref="IMonthColumnRouter.ResolveInstancesAsync"/>).</summary>
    /// <param name="router">The month router.</param>
    /// <param name="document">The document with the template version of the opened month.</param>
    /// <param name="table">The table with its columns.</param>
    /// <param name="period">The opened month.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyDictionary<int, int>> ForAsync(
        IMonthColumnRouter router, MonthRoutingDocument document, TableDef table, PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(document);

        if (!router.RoutesComputedVersion(document.TemplateVersionId))
        {
            return None;
        }

        var foreign = await router.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false);
        return foreign.Where(f => f.Column.IsComputed).ToDictionary(f => f.Column.Id, f => f.OwnerPeriod.Value);
    }
}

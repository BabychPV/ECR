// src/Ecr.Application/Recalculation/YearTotals.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Which calculated numbers of a version are totals of the year: they change with every open month, so no approved month is out of date for one
/// (owner, 25.12). The rule itself is <see cref="SharedNumberKinds"/>, the same answer the calculation goes by.
/// </summary>
public sealed class YearTotals
{
    private readonly SharedNumberKinds _kinds;

    private YearTotals(SharedNumberKinds kinds) => _kinds = kinds;

    /// <summary>The totals of a version.</summary>
    /// <param name="version">Version.</param>
    /// <param name="dependencies">Dependencies of its formulas.</param>
    public static YearTotals Of(TemplateVersionSnapshot version, IReadOnlyList<FormulaDependency> dependencies)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(dependencies);

        return new YearTotals(SharedNumberKinds.Of(version, dependencies));
    }

    /// <summary>Whether the formula makes a total.</summary>
    /// <param name="formulaDefId">Formula.</param>
    public bool IsMadeBy(int formulaDefId) => _kinds.Kind(formulaDefId) == SharedNumberKind.Total;

    /// <summary>Whether what is read of a column is a total: in every row that is read, and written by formulas alone.</summary>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowKey">The row that is read; <c>null</c> - any.</param>
    public bool IsRead(int columnDefId, string? rowKey) => _kinds.IsTotal(columnDefId, rowKey);

    /// <summary>Whether a person may type a number over it: that number no longer follows the months.</summary>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowKey">The row that is read; <c>null</c> - any.</param>
    public bool MayBeTyped(int columnDefId, string? rowKey) => _kinds.MayBeTyped(columnDefId, rowKey);
}

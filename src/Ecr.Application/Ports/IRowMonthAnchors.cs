// src/Ecr.Application/Ports/IRowMonthAnchors.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// fx-month-rows-two-numbers: a year table with its months in rows is kept and calculated in the first month of the year. What concerns a row of
/// November is therefore done by the calculation of that first month, even when every sheet of the first month is approved.
/// </summary>
public interface IRowMonthAnchors
{
    /// <summary>
    /// Those of the fully approved months that still have something to calculate: they are the first of their year and keep rows of a month
    /// whose sheet is not approved.
    /// </summary>
    /// <param name="approved">Document months with every sheet approved.</param>
    /// <param name="sheetDefId">Only the tables of this sheet; <c>null</c> - of all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The number of commands does not depend on the documents, tables, rows or months.</remarks>
    public Task<IReadOnlySet<CalculationTarget>> WithOpenRowsAsync(
        IReadOnlyCollection<CalculationTarget> approved, int? sheetDefId, CancellationToken ct);

    /// <summary>The month in which the rows of this month are kept; <c>null</c> - the sheet has no rows of this month, or it is that month.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="month">Month of the rows.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PeriodKey?> KeeperOfRowsAsync(int projectId, int sheetDefId, PeriodKey month, CancellationToken ct);
}

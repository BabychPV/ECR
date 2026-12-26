// src/Ecr.Application/Validation/UnitLimitScope.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// F82: which cells of a table the checked month answers for. In a year document every month shows the numbers of the whole year, and
/// one wrong number must neither stop all twelve months nor pass all of them.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A month column belongs to its month.</item>
/// <item>Another column belongs to the month of the row (<see cref="RowMonths"/>): the first month keeps these numbers, but an approval of
/// a month protects the rows of that month.</item>
/// <item>A number with neither month is shared by the year: every month answers for it, as it can change after the first month is submitted.
/// <see cref="IsShared"/> marks it, so that a view of the whole year names it once.</item>
/// </list>
/// A month without a period in the calendar has nobody to answer for it, so its row counts as one without a month.
/// </remarks>
public sealed class UnitLimitScope
{
    /// <summary>Every cell: a document that keeps each month apart, and a copy of a sheet, which keeps its values itself.</summary>
    public static readonly UnitLimitScope Everything = new(new HashSet<int>(), new HashSet<int>(), month: 0) { IsOfYear = false };

    private readonly IReadOnlySet<int> _ofOtherMonths;
    private readonly IReadOnlySet<int> _rowMonths;
    private readonly int _month;

    /// <summary>Makes the scope of one month.</summary>
    /// <param name="ofOtherMonths">Month columns of the other months.</param>
    /// <param name="rowMonths">Months of the calendar when the table has its months in rows, else empty.</param>
    /// <param name="month">The checked month, 1-12.</param>
    public UnitLimitScope(IReadOnlySet<int> ofOtherMonths, IReadOnlySet<int> rowMonths, int month)
    {
        _ofOtherMonths = ofOtherMonths;
        _rowMonths = rowMonths;
        _month = month;
    }

    /// <summary>Whether the months of the table show the numbers of one year.</summary>
    private bool IsOfYear { get; init; } = true;

    /// <summary>The scope of a table in a month.</summary>
    /// <param name="router">Owner months of columns; <c>null</c> (tests, a copy of a sheet) or off - everything.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Checked month.</param>
    /// <param name="table">Table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>The router remembers the document and the calendar of the year for the request: the number of tables adds no command.</remarks>
    public static async Task<UnitLimitScope> ForAsync(
        IMonthColumnRouter? router, long documentId, PeriodKey period, TableDef table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (router is not { Enabled: true }
            || !router.AppliesToTable(table)
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return Everything;
        }

        var foreign = await router.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false);
        var calendar = RowMonths.Has(table)
            ? await router.YearPeriodKeysAsync(document.ProjectId, period.Year, ct).ConfigureAwait(false)
            : [];
        return new UnitLimitScope(
            foreign.Where(f => f.Column.IsMonthColumn).Select(f => f.Column.Id).ToHashSet(),
            calendar.Select(key => new PeriodKey(key).Sequence).ToHashSet(),
            period.Sequence);
    }

    /// <summary>Whether the checked month answers for the cell.</summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="column">Column of the cell.</param>
    /// <param name="rowKey">Row of the cell.</param>
    public bool Includes(TemplateVersionSnapshot snapshot, ColumnDef column, string rowKey)
    {
        ArgumentNullException.ThrowIfNull(column);

        return !_ofOtherMonths.Contains(column.Id) && (MonthOfRow(snapshot, column, rowKey) is not { } month || month == _month);
    }

    /// <summary>Whether the cell is one number for all months of the year.</summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="column">Column of the cell.</param>
    /// <param name="rowKey">Row of the cell.</param>
    public bool IsShared(TemplateVersionSnapshot snapshot, ColumnDef column, string rowKey)
    {
        ArgumentNullException.ThrowIfNull(column);

        return IsOfYear && !column.IsMonthColumn && MonthOfRow(snapshot, column, rowKey) is null;
    }

    private int? MonthOfRow(TemplateVersionSnapshot snapshot, ColumnDef column, string rowKey)
        => !column.IsMonthColumn && _rowMonths.Count > 0
           && RowMonths.Of(snapshot, column.TableDefId, rowKey) is { } month && _rowMonths.Contains(month)
            ? month
            : null;
}

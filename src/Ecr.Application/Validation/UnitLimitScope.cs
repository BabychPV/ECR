// src/Ecr.Application/Validation/UnitLimitScope.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// F82, F334: which cells of a table the checked month answers for: the limits of units, the required cells, the rules and the relations.
/// In a year document every month shows the numbers of the whole year, and one wrong or missing number must neither stop all twelve months nor
/// pass all of them.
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

    /// <summary>Whether every cell of the table is of the checked month: there is nothing to leave to another one.</summary>
    public bool IsEverything => _ofOtherMonths.Count == 0 && _rowMonths.Count == 0;

    /// <summary>Whether the month of a cell depends on its row.</summary>
    public bool DependsOnRow => _rowMonths.Count > 0;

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

    /// <summary>Whether the checked month answers for the cell a finding about the table names; a finding without a cell is of every month.</summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="table">Table.</param>
    public Func<ValidationMessage, bool> Answers(TemplateVersionSnapshot snapshot, TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (IsEverything)
        {
            return static _ => true;
        }

        var columns = table.Columns.Where(c => !c.IsDeleted)
            .GroupBy(c => c.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return m => m.ColumnCode is null || m.RowKey is null || !columns.TryGetValue(m.ColumnCode, out var column)
                    || Includes(snapshot, column, m.RowKey);
    }

    /// <summary>
    /// F334: whether a condition over several cells is left to another month: it reads a cell of another month and none of the checked one.
    /// One that reads cells without a month only, or a cell of the checked month too, is checked here.
    /// </summary>
    /// <param name="snapshot">Template version of the table.</param>
    /// <param name="cells">The cells it reads; a row that is not known is <c>null</c>.</param>
    public bool LeavesToAnotherMonth(TemplateVersionSnapshot snapshot, IEnumerable<(ColumnDef Column, string? RowKey)> cells)
    {
        ArgumentNullException.ThrowIfNull(cells);

        return LeaveToAnotherMonth(snapshot, [.. cells.Select(c => (this, c.Column, c.RowKey))]);
    }

    /// <summary>The same for a condition over cells of several tables, each with the scope of its table.</summary>
    /// <param name="snapshot">Template version of the tables.</param>
    /// <param name="cells">The cells it reads.</param>
    public static bool LeaveToAnotherMonth(
        TemplateVersionSnapshot snapshot, params (UnitLimitScope Scope, ColumnDef Column, string? RowKey)[] cells)
    {
        ArgumentNullException.ThrowIfNull(cells);

        var ofAnother = false;
        foreach (var (scope, column, rowKey) in cells)
        {
            var month = rowKey is null ? null : scope.MonthOfRow(snapshot, column, rowKey);
            if (scope._ofOtherMonths.Contains(column.Id) || (month is { } other && other != scope._month))
            {
                ofAnother = true;
            }
            else if (column.IsMonthColumn || month is not null)
            {
                return false;
            }
        }

        return ofAnother;
    }

    /// <summary>
    /// F334: the other months of the year of a year document, as its calendar has them; empty - the document keeps each month apart. For what
    /// belongs to the document and not to a table.
    /// </summary>
    /// <param name="router">Owner months of columns; <c>null</c> (tests, a copy of a sheet) or off - none.</param>
    /// <param name="snapshot">Version of the month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Checked month.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlySet<DateOnly>> OtherMonthsAsync(
        IMonthColumnRouter? router, TemplateVersionSnapshot snapshot, long documentId, PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (router is not { Enabled: true } || !snapshot.YearLayout
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return new HashSet<DateOnly>();
        }

        var calendar = await router.YearPeriodKeysAsync(document.ProjectId, period.Year, ct).ConfigureAwait(false);
        return calendar.Where(key => key != period.Value)
            .Select(key => new DateOnly(period.Year, new PeriodKey(key).Sequence, 1))
            .ToHashSet();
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

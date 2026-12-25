// src/Ecr.Application/Security/LateColumnRule.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// A column that was added to the template after the approval of a month: the move of the document to the new version writes the pair
/// (approval, column) into <c>wf.ApprovedLateColumn</c>, the return of the month removes it.
/// </summary>
/// <param name="TableInstanceId">Table instance that is read.</param>
/// <param name="TableDefId">Its table.</param>
/// <param name="ColumnDefId">The column.</param>
/// <param name="PeriodKey">Month of the approval.</param>
/// <param name="Status">Stored state of the sheet in that month.</param>
/// <param name="Workflow">Mode of the template version: without approval an old state means nothing.</param>
public sealed record LateColumnMark(
    long TableInstanceId, int TableDefId, int ColumnDefId, int PeriodKey, DocumentStatus Status, WorkflowMode Workflow)
{
    /// <summary>
    /// Months of the year when one page and one value serve them all (a sheet with the months in columns, not a copy of it);
    /// 0 - the month has a page of its own.
    /// </summary>
    public int MonthsOfYearPage { get; init; }
}

/// <summary>A column that is late for at least one approved month.</summary>
/// <param name="TableInstanceId">Table instance that is read.</param>
/// <param name="TableDefId">Its table.</param>
/// <param name="ColumnDefId">The column.</param>
/// <param name="IsLeftOut">It is empty here: neither its value nor its default is shown or counted.</param>
/// <param name="Months">The approved months the column is no part of, in order.</param>
public sealed record LateColumn(long TableInstanceId, int TableDefId, int ColumnDefId, bool IsLeftOut, IReadOnlyList<int> Months);

/// <summary>A late column of one approved month of a document (<see cref="LateColumnRule"/>).</summary>
/// <param name="PeriodKey">The approved month.</param>
/// <param name="TableDefId">Table of the column.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> - the original.</param>
/// <param name="ColumnDefId">The column.</param>
/// <param name="IsOncePerYear">One value serves the whole year and stands in the first month, as the open months need it too.</param>
public sealed record LateColumnOfMonth(int PeriodKey, int TableDefId, long? SheetCopyId, int ColumnDefId, bool IsOncePerYear);

/// <summary>
/// The one rule of late columns, next to <see cref="LateRowRule"/>: a column added after a month was approved is no part of what was
/// approved, so that month neither shows nor counts it until it is reopened, and its approval does not protect the column.
/// </summary>
public static class LateColumnRule
{
    /// <summary>Whether the approval is older than the column.</summary>
    /// <param name="mark">The stored pair with the state of the month.</param>
    public static bool IsLate(LateColumnMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);

        return mark is { Status: DocumentStatus.Approved, Workflow: not WorkflowMode.None };
    }

    /// <summary>The late columns of what is read.</summary>
    /// <param name="view">What it is read for.</param>
    /// <param name="periodKey">Month of the table instances.</param>
    /// <param name="marks">Marks of the sheets of the instances: of this month, for the page of a year of all its months.</param>
    /// <remarks>
    /// A value that stands once for the whole year belongs to the open months as well. Its page shows it and names the approved months;
    /// it leaves the column out only when no month of the year has it. Whatever reads ONE month goes by the approval of that month.
    /// </remarks>
    public static IReadOnlyList<LateColumn> Of(LateRowsOf view, PeriodKey periodKey, IEnumerable<LateColumnMark> marks)
    {
        ArgumentNullException.ThrowIfNull(marks);

        var result = new List<LateColumn>();
        foreach (var column in marks.Where(IsLate).GroupBy(m => (m.TableInstanceId, m.TableDefId, m.ColumnDefId)))
        {
            var ofYear = column.Max(m => m.MonthsOfYearPage);
            var wholeYear = view == LateRowsOf.Page && ofYear > 0;
            List<int> months = [.. column.Select(m => m.PeriodKey).Where(m => wholeYear || m == periodKey.Value).Distinct().Order()];
            if (months.Count > 0)
            {
                result.Add(new LateColumn(
                    column.Key.TableInstanceId, column.Key.TableDefId, column.Key.ColumnDefId,
                    IsLeftOut: !wholeYear || months.Count >= ofYear, months));
            }
        }

        return result;
    }
}

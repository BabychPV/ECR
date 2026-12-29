// src/Ecr.Application/Permits/History/YearNumbers.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// F05: a year sheet keeps a table without months in its columns once, in the first month, and shows it in every month. A number is divided between permits
/// in the month of its row, whatever month shows or keeps it; one of a row without a month - in the month that keeps it.
/// </summary>
internal sealed class YearNumbers
{
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly int _period;
    private readonly HashSet<int> _calendar;

    private YearNumbers(TemplateVersionSnapshot snapshot, PeriodKey period, HashSet<int> calendar)
        => (_snapshot, _period, _calendar) = (snapshot, period.Value, calendar);

    /// <summary>With the months of a project whose version keeps such tables once; no command.</summary>
    /// <param name="snapshot">Version of the month.</param>
    /// <param name="period">Month.</param>
    /// <param name="calendar">The months the project has in this year; none - every month keeps its numbers itself.</param>
    public static YearNumbers Of(TemplateVersionSnapshot snapshot, PeriodKey period, IEnumerable<int> calendar)
        => new(snapshot, period, [.. calendar]);

    /// <summary>Asks for the months of the year: two commands, and only for a year sheet that has such a table (in January: with months in its rows).</summary>
    /// <param name="periods">Periods; <c>null</c> - tests.</param>
    /// <param name="snapshot">Version of the month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="bounds">Its days: a quarter or a year keeps its numbers itself.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<YearNumbers> ReadAsync(
        IPeriodStore? periods, TemplateVersionSnapshot snapshot, long documentId, PeriodKey period, PeriodBounds? bounds, CancellationToken ct)
    {
        var january = (period.Year * 100) + 1;
        if (periods is null || bounds?.SingleMonth is null || !snapshot.YearLayout
            || !snapshot.Sheets.SelectMany(s => s.Tables).Any(t => IsKeptOnce(t) && (period.Value > january || RowMonths.Has(t))))
        {
            return Of(snapshot, period, []);
        }

        var months = await periods
            .FindPeriodStatesAsync(documentId, [.. Enumerable.Range(january, PeriodCalendar.MaxSequence)], ct)
            .ConfigureAwait(false);
        List<int> calendar = [.. months.Where(m => m.Value is not null).Select(m => m.Key)];

        // A project of its own periods may have one of a single month: it keeps its numbers itself.
        return calendar.Exists(m => m != period.Value)
               && (await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false) is null or PeriodKind.Monthly)
            ? Of(snapshot, period, calendar.Append(period.Value))
            : Of(snapshot, period, []);
    }

    /// <summary>The month a number of the row belongs to: that is where it is divided, and its parts are kept under this key.</summary>
    /// <param name="table">Table.</param>
    /// <param name="sheetCopyId">Copy of the sheet: it keeps its numbers in every month.</param>
    /// <param name="rowKey">Row.</param>
    public int MonthOf(TableDef table, long? sheetCopyId, string rowKey)
    {
        if (_calendar.Count == 0 || sheetCopyId is not null || !IsKeptOnce(table))
        {
            return _period;
        }

        // A row of a month the project does not have is on no page of its own: it stays with the first month, as a row without a month.
        return RowMonths.Of(_snapshot, table.Id, rowKey) is { } month && _calendar.Contains((_period / 100 * 100) + month)
            ? (_period / 100 * 100) + month
            : _calendar.Min();
    }

    /// <summary>Whether the numbers of the row, shown or kept in this month, are divided in another one.</summary>
    /// <param name="table">Table.</param>
    /// <param name="sheetCopyId">Copy of the sheet.</param>
    /// <param name="rowKey">Row.</param>
    public bool AreOfAnotherMonth(TableDef table, long? sheetCopyId, string rowKey) => MonthOf(table, sheetCopyId, rowKey) != _period;

    private static bool IsKeptOnce(TableDef table) => table is { IsDeleted: false, LayoutKind: TableLayoutKind.PerPeriodInstance };
}

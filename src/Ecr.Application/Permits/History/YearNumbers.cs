// src/Ecr.Application/Permits/History/YearNumbers.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>
/// F05: a year sheet keeps a table without months in its columns once, in the first month, and shows it in every month. A later month has only the rows of
/// that month to divide between permits; the other numbers belong to another month or to the year.
/// </summary>
internal sealed class YearNumbers
{
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly int _laterMonth;

    private YearNumbers(TemplateVersionSnapshot snapshot, int laterMonth) => (_snapshot, _laterMonth) = (snapshot, laterMonth);

    /// <summary>Asks whether the month is a later one of its year: two commands, and only for a year sheet that has such a table.</summary>
    /// <param name="periods">Periods; <c>null</c> - tests.</param>
    /// <param name="snapshot">Version of the month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="bounds">Its days: a quarter or a year keeps its numbers itself.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<YearNumbers> ReadAsync(
        IPeriodStore? periods, TemplateVersionSnapshot snapshot, long documentId, PeriodKey period, PeriodBounds? bounds, CancellationToken ct)
    {
        var first = (period.Year * 100) + 1;
        if (periods is null || bounds?.SingleMonth is not { } month || period.Value <= first || !snapshot.YearLayout
            || !snapshot.Sheets.SelectMany(s => s.Tables).Any(IsKeptOnce))
        {
            return new YearNumbers(snapshot, 0);
        }

        var earlier = await periods
            .FindPeriodStatesAsync(documentId, [.. Enumerable.Range(first, period.Value - first)], ct)
            .ConfigureAwait(false);

        // A project of its own periods may have one of a single month: it keeps its numbers itself.
        var isLater = earlier.Values.Any(state => state is not null)
            && await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false) is null or PeriodKind.Monthly;
        return new YearNumbers(snapshot, isLater ? month : 0);
    }

    /// <summary>Whether the numbers of the row, shown in this month, belong to another month or to the year.</summary>
    /// <param name="table">Table.</param>
    /// <param name="sheetCopyId">Copy of the sheet: it keeps its numbers in every month.</param>
    /// <param name="rowKey">Row.</param>
    public bool AreOfAnotherMonth(TableDef table, long? sheetCopyId, string rowKey)
        => _laterMonth != 0 && sheetCopyId is null && IsKeptOnce(table) && RowMonths.Of(_snapshot, table.Id, rowKey) != _laterMonth;

    private static bool IsKeptOnce(TableDef table) => table is { IsDeleted: false, LayoutKind: TableLayoutKind.PerPeriodInstance };
}

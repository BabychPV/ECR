// src/Ecr.Application/Permits/PermitReportMonths.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Permits;

/// <summary>Which approved months would show something else when the permit windows of the reports change.</summary>
internal static class PermitReportMonths
{
    /// <summary>
    /// Windows that exist only before or only after the change. A window is the same when the permit, its number (letter for letter) and
    /// both ends are: a report row shows all four.
    /// </summary>
    /// <param name="before">Windows before the change.</param>
    /// <param name="after">Windows after it.</param>
    internal static IReadOnlyList<PermitReportWindow> ChangedWindows(IReadOnlyList<PermitReportWindow> before, IReadOnlyList<PermitReportWindow> after)
        => [.. before.Except(after), .. after.Except(before)];

    /// <summary>Months with a day in one of the windows. A window of a flag the stream doesn't use doesn't count.</summary>
    /// <param name="months">Approved months, once per flag their stream uses.</param>
    /// <param name="windows">Changed windows.</param>
    internal static IReadOnlyList<(string StreamCode, int PeriodKey)> Touched(
        IReadOnlyList<PermitReportMonth> months, IReadOnlyList<PermitReportWindow> windows)
    {
        var byFlag = windows.ToLookup(w => w.FlagField, StringComparer.OrdinalIgnoreCase);
        return
        [
            .. months
                .Where(m => byFlag[m.FlagField].Any(w => Touches(w, m.PeriodKey)))
                .Select(m => (m.StreamCode, m.PeriodKey))
                .Distinct()
                .OrderBy(m => m.PeriodKey)
                .ThenBy(m => m.StreamCode, StringComparer.Ordinal),
        ];
    }

    private static bool Touches(PermitReportWindow window, int periodKey)
    {
        var first = new DateOnly(periodKey / 100, periodKey % 100, 1);
        return window.ValidFrom < first.AddMonths(1) && window.ValidTo > first;
    }
}

// src/Ecr.Application/Permits/PermitReportMonths.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Permits;

/// <summary>Which approved months would show something else when the permit windows of the reports change.</summary>
internal static class PermitReportMonths
{
    /// <summary>
    /// Months with a day in a window that exists only before or only after the change. A window is the same when the permit, its number
    /// (letter for letter) and both ends are: a report row shows all four. A window of another flag doesn't count.
    /// </summary>
    /// <param name="months">Approved months, once per flag their stream uses.</param>
    /// <param name="before">Windows before the change.</param>
    /// <param name="after">Windows after it.</param>
    internal static IReadOnlyList<(string StreamCode, int PeriodKey)> Changed(
        IReadOnlyList<PermitReportMonth> months, IReadOnlyList<PermitReportWindow> before, IReadOnlyList<PermitReportWindow> after)
    {
        var changed = before.Except(after).Concat(after.Except(before)).ToLookup(w => w.FlagField, StringComparer.OrdinalIgnoreCase);
        return
        [
            .. months
                .Where(m => changed[m.FlagField].Any(w => Touches(w, m.PeriodKey)))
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

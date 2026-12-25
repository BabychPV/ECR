using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Whether a recalculation of formulas writes into a sheet. <see cref="RecalculationService"/> decides by it, and the preview of a move to
/// another template version asks it which approved months would show another number, so the two can't differ.
/// </summary>
internal static class SheetWriteRule
{
    /// <summary>What belongs to one month: an approved sheet is written only if an administrator asked for it.</summary>
    /// <param name="status">State of the sheet in the month.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="writeSubmitted">The pass writes submitted sheets too: every recalculation job does.</param>
    /// <param name="writeApproved">An administrator confirmed "approved too".</param>
    /// <param name="approverEditSheets">Submitted sheets an approver edits.</param>
    public static bool Writes(
        DocumentStatus status, int sheetDefId, bool writeSubmitted, bool writeApproved, IReadOnlySet<int>? approverEditSheets)
        => status is not (DocumentStatus.Submitted or DocumentStatus.Approved)
           || (status == DocumentStatus.Approved && writeApproved)
           || (status == DocumentStatus.Submitted && (writeSubmitted || approverEditSheets?.Contains(sheetDefId) == true));

    /// <summary>
    /// What the months of a year share (<see cref="AnnualPeriodRule.IsKeptOnce"/>): written while any month is open, also when the first
    /// month, where it is kept, is approved.
    /// </summary>
    /// <param name="months">States of the sheet in all months of the year; a month without a state is a draft.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="writeSubmitted">As in <see cref="Writes"/>.</param>
    /// <param name="writeApproved">As in <see cref="Writes"/>.</param>
    /// <param name="approverEditSheets">As in <see cref="Writes"/>.</param>
    public static bool WritesYear(
        IEnumerable<DocumentStatus> months, int sheetDefId, bool writeSubmitted, bool writeApproved, IReadOnlySet<int>? approverEditSheets)
        => Writes(AnnualPeriodRule.AggregateStatus(months), sheetDefId, writeSubmitted, writeApproved, approverEditSheets);
}

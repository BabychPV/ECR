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

    /// <summary>
    /// Whether a shared number stays as it is although <see cref="WritesYear"/>: an approved month shows it, and an approved number changes only
    /// where the owner allowed it (22.12). A total follows the open months. A number of months follows them as long as everything else in it
    /// is what it was at the approval; otherwise all of it stays, as a part of a number can't be written. A number without a month stays.
    /// </summary>
    /// <param name="kind">Kind of the formula, <see cref="SharedNumberKinds"/>.</param>
    /// <param name="changed">
    /// Something else the number of months reads is another one than at the approval, or nobody can tell, or the number was kept before: a month
    /// may have been approved with the kept one.
    /// </param>
    public static bool KeepsShared(SharedNumberKind kind, bool changed)
        => kind == SharedNumberKind.Shared || (kind == SharedNumberKind.OfMonths && changed);

    /// <summary>
    /// Whether a move to another version is refused because it changes the formula of a shared number under an approved month. A total may get
    /// another formula, the person reads it before the move. A number of months may not, also when the whole year is approved: the first
    /// month returned to work would bring the new formula into the others. A number without a month stays then, so it is refused only while
    /// the year is written.
    /// </summary>
    /// <param name="kind">Kind of the formula in the target version.</param>
    /// <param name="writesYear">Result of <see cref="WritesYear"/>.</param>
    public static bool RefusesNewFormula(SharedNumberKind kind, bool writesYear)
        => kind == SharedNumberKind.OfMonths || (kind != SharedNumberKind.Total && writesYear);
}

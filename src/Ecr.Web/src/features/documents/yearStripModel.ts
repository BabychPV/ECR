/**
 * ✎ g3 (mockup `projects-documents-1108.html`, `.ms` / `CELL`): the state of a 12-month strip cell — ONE of five
 * legend values (Open · Submitted · Approved · Locked · Not open yet) plus "Returned" for a returned one.
 *
 * ⛔ Root of the defect "the strip draws only empty frames": a cell took only the document's APPROVAL state for the month
 * (`periodStates`), and in it an open, locked and not-yet-open month are all `Draft` (the server returns
 * `Scheduled` months as `Draft`), and `Draft` has the same tone as `Approved`. So in a year where almost everything is drafts,
 * the 12 cells of a row looked identical and told nothing. Now an unsubmitted month takes the PERIOD state from the project
 * calendar (`GET /projects/{id}/periods`): open, locked or not yet open.
 */
export type StripCell =
  | 'open'
  | 'late'
  | 'submitted'
  | 'approved'
  | 'returned'
  | 'locked'
  | 'reopened'
  | 'notOpen'
  | 'noApproval'
  | 'unknown';

/**
 * Cell state from (the document's approval state for the month, the project period state, whether the exception "month opened for
 * THIS document" applies).
 *
 * ✎ 10.11 (human's word): a closed month opened for one document (`reopenedPeriods` of the list row) — the state
 * "reopened" only in this document's row; the other documents of the month stay "locked". The document's approval state
 * (submitted / approved / returned) is more important: the exception only replaces the PERIOD state.
 */
export function stripCell(documentState: string | null, periodState: string | null, reopened = false): StripCell {
  if (documentState === 'Approved') return 'approved';
  if (documentState === 'Submitted' || documentState === 'PartlySubmitted') return 'submitted';
  if (documentState === 'Rejected') return 'returned';
  if (reopened) return 'reopened';
  // ✎ B147 (B75): a template version for a month without submission and approval — "no approval", not the period state (a draft
  // of such a month says nothing). The exception "opened for the document" weighs more: it is about whether input is possible.
  if (documentState === 'NoApproval') return 'noApproval';

  switch (periodState) {
    case 'Open':
      return 'open';
    // ✎ F13 g3 (09.11): Grace — a separate state "Late (flagged)", as on the Periods tab (a reopened month is also
    // Grace); before, the strip said "Open" while Periods said "Late".
    case 'Grace':
      return 'late';
    case 'Closed':
      return 'locked';
    case 'Scheduled':
      return 'notOpen';
    default:
      return 'unknown';
  }
}

/**
 * Legend order — as in the mockup (O, S, A, L, N), "Late" right after "Open", ✎ 10.11 "Reopened for this document" right after
 * "Locked" and "Returned" at the end.
 */
export const StripLegend: readonly StripCell[] = [
  'open',
  'late',
  'submitted',
  'approved',
  'locked',
  'reopened',
  'notOpen',
  'returned',
  // ✎ B147: "no approval" — last, outside the approval states.
  'noApproval',
];

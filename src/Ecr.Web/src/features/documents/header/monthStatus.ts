/**
 * ✎ doc-header-redesign (mockup v5, human 09.12: "color must mean status; labels must be understandable"): ONE palette
 * of month states for the chip, the 12-month strip and the document header legend. The colors are the same tokens as in the month cells of the
 * documents list (`documentsList.css`, `.ecr-year-strip-box[data-cell]`): draft — grey, submitted — accent, returned —
 * warning, approved — success. Grey — ONLY a draft.
 *
 * ✎ doc-head-a2 (mockup A″): the "Next step" row and the "Not submitted yet" caption are removed — the role and deadline are given by `headModel.ts`.
 */

/** Palette cell (the `data-cell` attribute of the chip, strip and legend). */
export type MonthCell = 'draft' | 'submitted' | 'returned' | 'approved' | 'unknown';

/** Legend order. */
export const LegendStates = ['Draft', 'Submitted', 'Rejected', 'Approved'] as const;

/** Sheet state for a month (server code) → palette cell; an unknown state — `unknown` (no state color). */
export function monthCellOf(status: string | null | undefined): MonthCell {
  switch (status) {
    case 'Draft':
      return 'draft';
    case 'Submitted':
      return 'submitted';
    case 'Rejected':
      return 'returned';
    case 'Approved':
      return 'approved';
    default:
      return 'unknown';
  }
}

/** Which process actions the model gave this person over the header month (after the month is chosen). */
export interface HeadActions {
  readonly submit: boolean;
  /** Approve or "Return for edits" (Reject) of a submitted month. */
  readonly decide: boolean;
  /** "Reopen for edits" of an approved (in a regular document — and submitted) month. */
  readonly reopen: boolean;
}

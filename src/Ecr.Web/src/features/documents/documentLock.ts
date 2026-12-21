import type { components } from '@/api/schema';

type PeriodState = components['schemas']['PeriodState'];
type ProjectStatus = components['schemas']['ProjectStatus'];

/**
 * Why the document is not editable for this period — one reason, the most important
 * (`F-18`).
 *
 * ⛔ Live on the stand: in a closed period and in an archived project the screen
 * said nothing — there was no banner, "Submit", "Import" and "Recalculate" stood
 * active, and the server refused each. Cells were greyed out without explanation, and
 * the submitted sheet banner (guide, section 5.3) did not appear at all.
 *
 * ⚠ The order is from broader to narrower: an archived project closes everything, a closed
 * (or not yet opened) period — all sheets of the period, the sheet state — only itself.
 * One reason is shown: a second under the first would add nothing — editing is
 * impossible anyway.
 */
export type DocumentLock = 'projectArchived' | 'periodClosed' | 'periodNotOpen' | 'sheetSubmitted' | 'sheetApproved' | 'periodClosedAdmin';

/** What is known about the document for the decision. `undefined` — not read yet. */
interface DocumentLockFacts {
  /** As a string from the document card (projectStatus, PSS-19a); null/undefined — unknown. */
  readonly projectStatus: ProjectStatus | string | null | undefined;
  readonly periodState: PeriodState | undefined;
  readonly sheetState: string;
  /**
   * ✎ P-1130-ADMIN-ALL (AC-45): the card's decision (`administersAll`) — a closed period does not stop this person (the server writes a trace);
   * `periodClosedAdmin` — reference only, does not lock actions.
   */
  readonly administersAll?: boolean | null | undefined;
}

export function documentLockOf(facts: DocumentLockFacts): DocumentLock | null {
  if (facts.projectStatus === 'Archived') return 'projectArchived';
  if (facts.periodState === 'Closed' && facts.administersAll !== true) return 'periodClosed';
  if (facts.periodState === 'Scheduled') return 'periodNotOpen';
  if (facts.sheetState === 'Submitted') return 'sheetSubmitted';
  if (facts.sheetState === 'Approved') return 'sheetApproved';

  return facts.periodState === 'Closed' ? 'periodClosedAdmin' : null;
}

/**
 * Whether the reason closes the data-changing ACTIONS — submission, import, recalculation.
 *
 * ⚠ The sheet state is not included here: its actions are already decided by the transition table
 * (`transitions.ts`) — a submitted sheet does not show "Submit" anyway, but shows
 * "Approve"/"Return for edits", which must not be closed.
 */
export function locksDataActions(lock: DocumentLock | null): boolean {
  return lock === 'projectArchived' || lock === 'periodClosed' || lock === 'periodNotOpen';
}

/**
 * AN-39 (L8-12, L8-13): whether the document's sheets for the period include a submitted or approved one -
 * the server then refuses to recalculate the document and to edit its header.
 */
export function hasLockedSheet(sheetStates: Readonly<Record<string, string>> | undefined): boolean {
  return Object.values(sheetStates ?? {}).some((state) => state === 'Submitted' || state === 'Approved');
}

/**
 * RC15-C → ✎ DOCUX L1 (BUG-1): whether ALL the document's sheets are APPROVED — only then does the server have nothing to calculate
 * (UAT-recalc-ux 07.11: a submitted sheet is recalculated, only an approved one is skipped).
 */
export function allSheetsApproved(sheetStates: Readonly<Record<string, string>> | undefined): boolean {
  const states = Object.values(sheetStates ?? {});
  return states.length > 0 && states.every((state) => state === 'Approved');
}

/**
 * ✎ integ-required-inputs-submit-gap AC-3 (human 02.12: "if my equipment did not work in this month — then I
 * submitted and there should be no warnings, but if I go back to draft — yes, they should come back").
 *
 * A month locked by the workflow (the sheet for the period is SUBMITTED or APPROVED) shows and counts no "Missing input" —
 * neither Issues nor the table badge. Saved issues are not deleted: returning the month to draft brings them back.
 * Keys — "table × period" and "table × month number" (a "year" row carries `monthNumber`, not a period).
 */
export const lockedMonthKey = (tableDefId: number, periodKey: number): string => `${String(tableDefId)}|${String(periodKey)}`;

export const lockedMonthNumberKey = (tableDefId: number, monthNumber: number): string => `${String(tableDefId)}|m${String(monthNumber)}`;

/**
 * The kinds of a missing input. An input kept by month in a longer period is one of them: the server stores it as `MissingInputs` and names it
 * when it is read, so the list of documents cannot tell them apart and leaves out both.
 */
const MissingInputKinds: ReadonlySet<string> = new Set(['MissingInputs', 'InputsByMonth']);

/** A "missing inputs" issue of a month locked by the workflow. */
export function isLockedMissingInput(
  issue: { readonly kind: string; readonly monthNumber?: number | null },
  tableDefId: number | undefined,
  periodKey: number | null,
  locked: ReadonlySet<string>,
): boolean {
  if (!MissingInputKinds.has(issue.kind) || tableDefId === undefined || locked.size === 0) return false;
  if (periodKey !== null && locked.has(lockedMonthKey(tableDefId, periodKey))) return true;

  return issue.monthNumber != null && locked.has(lockedMonthNumberKey(tableDefId, issue.monthNumber));
}

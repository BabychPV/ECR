import { allSheetsApproved } from '@/features/documents/documentLock';

/**
 * ✎ DOCUX L1 / Q3 of the coordinator: the SINGLE place of the decision "can this sheet × period be recalculated" on the client.
 *
 * The client follows the server's truth. The calculation state contract (lane doc-ux-server, L3) returns for sheet × period the actual
 * "can recalculate": as soon as the field exists (`serverCanRecalculate !== undefined/null`), the decision takes IT, and the rule below
 * does not apply. Until then, the server's rule reproduced here (`RecalculateDocumentHandler`, ST-3 confirmed 26.11): a submitted sheet
 * is recalculated; "nothing to calculate" only when the original and every copy are approved; a yearly document does not refuse.
 */
export type RecalcBlock = 'sheetApproved' | 'allApproved' | 'locked' | null;

export interface RecalcAvailabilityInput {
  readonly yearLayout: boolean;
  /** Sheet state on the screen (`Draft`, `Submitted`, `Approved`, …). */
  readonly state: string;
  /** Sheet code: states of its original and copies in `sheetStates` (`CODE`, `CODE#copy`); without it only `state`. */
  readonly sheetCode?: string | null | undefined;
  /** Sheet states of the document for the period (card). */
  readonly sheetStates: Readonly<Record<string, string>> | undefined;
  /** Server response "can recalculate" (contract L3); `null`/`undefined` means the server does not return the field yet. */
  readonly serverCanRecalculate?: boolean | null | undefined;
  /** Why the server says "no" (`staleMonths[].lockedReason`): `approved` means approved; otherwise closed / not open / archive. */
  readonly serverLockedReason?: string | null | undefined;
}

/**
 * Server response from `calc-status` (`staleMonths[]`): there is a stale month that recalculation will recalculate: "yes";
 * there are stale ones but recalculation will recalculate none: "no" with the reason of the first; no stale ones: `null` (the server says nothing,
 * the decision follows the rule below). A month that is out of date only because it is approved (`approved`) says nothing about the other months
 * of a yearly document: it is left out, otherwise one marked month would take "Recalculate" from the whole year.
 */
export function serverEligibility(
  staleMonths: readonly { readonly recalculable: boolean; readonly lockedReason: string | null }[] | undefined,
): { readonly canRecalculate: boolean | null; readonly lockedReason: string | null } {
  const months = (staleMonths ?? []).filter((month) => month.recalculable || month.lockedReason !== 'approved');
  if (months.length === 0) return { canRecalculate: null, lockedReason: null };
  if (months.some((month) => month.recalculable)) return { canRecalculate: true, lockedReason: null };

  return { canRecalculate: false, lockedReason: months[0]?.lockedReason ?? null };
}

export function recalcBlockOf(input: RecalcAvailabilityInput): RecalcBlock {
  if (input.serverCanRecalculate !== undefined && input.serverCanRecalculate !== null) {
    if (input.serverCanRecalculate) return null;
    return input.serverLockedReason === 'approved' || input.serverLockedReason === undefined || input.serverLockedReason === null ? 'sheetApproved' : 'locked';
  }
  if (input.yearLayout) return null;
  // Server: "nothing to calculate" only when the original and EVERY copy of the sheet are approved.
  const code = input.sheetCode ?? null;
  const own = code === null ? [] : Object.entries(input.sheetStates ?? {}).filter(([key]) => key === code || key.startsWith(`${code}#`));
  if (own.length > 0 ? own.every(([, value]) => value === 'Approved') : input.state === 'Approved') return 'sheetApproved';

  return allSheetsApproved(input.sheetStates) ? 'allApproved' : null;
}

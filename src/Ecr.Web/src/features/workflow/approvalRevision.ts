/**
 * ✎ Audit BL-1: the revision of the approval state the screen is IN SYNC with, per document × sheet × period ×
 * copy — what the approver saw. `POST …/approve` sends it as `expectedStatusRevision`; the server refuses with
 * `409 err.ECR-DOC-0409.approvalStateChanged` when the sheet moved since (recalled, re-submitted, another step, restart).
 *
 * ⛔ Only the live poll of the open sheet (`useSheetChanges`) writes it, and only while the data on the screen is not
 * behind: a transition that came together with someone else's data change (recall → edit → resubmit) does NOT move it
 * until the sheet is refreshed — otherwise the approver would approve numbers they have not seen.
 * ⚠ Not a query: no data to cache, a value shared between two components without common props (the poll lives in
 * the grid chunk, the buttons in the action bar) — the same shape as `statusStale.ts`.
 */
const seen = new Map<string, string>();

function keyOf(documentId: number, sheetDefId: number, periodKey: number, sheetCopyId: number | null): string {
  return `${String(documentId)}:${String(sheetDefId)}:${String(periodKey)}:${sheetCopyId === null ? '' : String(sheetCopyId)}`;
}

/** The screen is in sync with `revision` (baseline of the poll, a transition without foreign data, a refresh). */
export function acknowledgeApprovalRevision(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null,
  revision: string,
): void {
  seen.set(keyOf(documentId, sheetDefId, periodKey, sheetCopyId), revision);
}

/** Forget what the screen saw (the poll chain ended, or an own action moved the state — the next poll re-reads it). */
export function forgetApprovalRevision(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null,
): void {
  seen.delete(keyOf(documentId, sheetDefId, periodKey, sheetCopyId));
}

/** The revision the approver saw; `null` — unknown (no live poll for this sheet × period), the field is not sent. */
export function seenApprovalRevision(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null,
): string | null {
  return seen.get(keyOf(documentId, sheetDefId, periodKey, sheetCopyId)) ?? null;
}

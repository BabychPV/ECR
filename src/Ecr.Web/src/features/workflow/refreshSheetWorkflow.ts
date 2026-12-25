import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { retiredFieldReadsOf } from '@/features/documents/retiredReads/api';
import { invalidateSlices } from '@/features/grid/sliceCache';

/** Sheet × period whose approval state changed. */
export interface SheetAddress {
  readonly sheetDefId: number;
  readonly periodKey: number;
}

/**
 * Re-reads everything that depends on the approval state of a sheet × period — ONE list for both callers:
 * own workflow actions (`useSheetActions`) and a transition by someone else seen by the live poll (LIVE-STATUS).
 *
 * - `['document', id, period]` — summary (sheet states → banner, lock, buttons), workflow history, recall and
 *   approver-edit availability (all under this prefix);
 * - ⛔ AN-28/L8-02: slices of THIS sheet — `cellPermissions` depend on the state (`EditRules.CanEdit` →
 *   `DocumentSubmitted`); other sheets' slices are only marked stale;
 * - ✎ D-441: submission target and month-column statuses depend on the states of the sheet in ALL periods;
 * - retired registry fields in Issues: an approved month says nothing, one given back does; for a year document every month counts.
 *   Not awaited (a warning, not the state of the sheet);
 * - ✎ D-449: "Awaiting approval" / "Returned" in My tasks — not awaited (not this page).
 */
export async function refreshSheetWorkflow(client: QueryClient, documentId: number, at: SheetAddress): Promise<void> {
  // speed-first-open (AC-1): `calculation-issues(-year)` lie under the same prefix, but do not depend on the submission state
  // and are the heaviest (a year ≈ 4 s on the server): an `await` on them held the mutation resolution (button, "Submitted" toast) for ~7 s, and the slice
  // waited in the queue behind them. They are invalidated just the same (re-read), but the mutation resolution does not wait for them.
  const summary = queryKeys.document.summary(documentId, at.periodKey);
  const issues = (heavy: boolean) => ({
    queryKey: summary,
    predicate: (query: { queryKey: readonly unknown[] }) => String(query.queryKey[3]).startsWith('calculation-issues') === heavy,
  });
  void client.invalidateQueries(issues(true));
  // The submission targets of OTHER sheets (tab states) do not depend on this action — they are re-read without waiting.
  void client.invalidateQueries({
    queryKey: ['submission-target', documentId],
    predicate: (query) => query.queryKey[2] !== at.sheetDefId,
  });
  // Three independent re-reads — in parallel (before — one after another: the sum of three queues instead of the longest).
  await Promise.all([
    client.invalidateQueries(issues(false)),
    invalidateSlices(client, { documentId, periodKey: at.periodKey, sheetDefId: at.sheetDefId }),
    client.invalidateQueries({ queryKey: ['submission-target', documentId, at.sheetDefId] }),
  ]);
  void client.invalidateQueries({ queryKey: retiredFieldReadsOf(documentId) });
  void client.invalidateQueries({ queryKey: ['approval-queue'] });
  void client.invalidateQueries({ queryKey: ['returned-sheets'] });
  // ✎ project-window (stage 6): "Project tasks" (sheets for archiving) also changes with submission/approval.
  void client.invalidateQueries({ queryKey: ['project-tasks'] });
}

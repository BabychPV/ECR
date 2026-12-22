import type { QueryClient } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { noteDocumentChanged } from '@/features/documents/issues/savedEdits';
import { refreshStaleness } from './cellPatchRequest';

/**
 * What changed, and how much of the document the caller needs re-read:
 * - `input` - an input of the calculation changed for sure (a row added or deleted, new cell values): the results of the period
 *   are out of date, so the header says it at once, as after a cell edit, and only the status is asked;
 * - `status` - only the server knows whether the results depend on the change (header fields): only the status is asked;
 * - `period` / `document` - the same, and the caller needs the card and lists under this key too. The status lies under the same
 *   key, so it is ONE request, not two.
 */
export type DataChange =
  | { readonly kind: 'input' | 'status' | 'period'; readonly periodKey: number }
  | { readonly kind: 'document' };

/**
 * fx-stale-on-row-delete: the ONE reaction of the open document to a change of its data that is not a cell PATCH - a row added or
 * deleted, an import, a permit, a header field, a sheet copy. A cell PATCH calls the same core with its cells (`refreshStaleness`).
 *
 * ⛔ Re-reading `calc-status` once is not enough: the server keeps the staleness part for 4 s and queues the automatic
 * recalculation later, and a chip that got «up to date» stops asking. So every change also opens the wait window
 * (`noteDocumentChanged` → `calcStatusPollMs`): the user who deleted a row used to see «Calculated with issues» for over 60 s.
 *
 * ⚠ Call it BEFORE `followRecalculation`: the follower marks the change whose job it waits for. Table slices are not touched here.
 * A new action of this kind is caught by `dataChangeRefresh.guard.test.ts`.
 */
export function refreshAfterDataChange(queryClient: QueryClient, documentId: number, change: DataChange): Promise<void> {
  if (change.kind === 'input') {
    refreshStaleness(queryClient, documentId, change.periodKey);
    return Promise.resolve();
  }

  noteDocumentChanged(documentId);
  if (change.kind === 'status') return queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, change.periodKey), exact: true });

  return queryClient.invalidateQueries({
    queryKey: change.kind === 'period' ? ['document', documentId, change.periodKey] : ['document', documentId],
  });
}

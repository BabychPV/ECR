import type { JSX } from 'react';
import { useDocumentPending } from './documentPending';

/**
 * Unsaved edits of the document (`D14-12`) as a separate lazy chunk.
 *
 * ⛔ Why separate. `useDocumentPending` pulls in `documentPending.ts` and all of `autosave.ts` (slice saving, rejection parsing, permission
 * rules, manual values instead of formulas, ≈4 KB gzip), while the document page stood at the edge of the `D-132` budget.
 * Edits appear only together with the grid, so the page loads this module in THE SAME `Promise.all` as
 * `SheetWorkspace` and mounts the host EARLIER than the grid: the store is open on the document before the first edit.
 */
export function DocumentPendingHost({
  documentId,
  ownerUserId,
}: {
  readonly documentId: number;
  readonly ownerUserId: number | undefined;
}): JSX.Element | null {
  useDocumentPending(documentId, ownerUserId);

  return null;
}

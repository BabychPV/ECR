import type { QueryClient } from '@tanstack/react-query';

/**
 * Key of fill level and errors of document tables (`GET …/tables/status`, `useTableStatus`).
 *
 * ⚠ A separate module without dependencies: the key is invalidated by both the grid chunk (end of recalculation) and the page (end of validation).
 */
export const tableStatusKey = (documentId: number, periodKey: number) => ['document-tables-status', documentId, periodKey] as const;

/**
 * ✎ integ-issues-freshness (c): the red table error counter (the last saved CHECK summary) and the fill
 * dots of the table tree went stale until reload — the key was invalidated only by the sheet copies strip. Now — after
 * every check (manual and the quiet one after saving) and after the end of recalculation; all periods of the document.
 */
export function refreshTableStatus(queryClient: QueryClient, documentId: number): void {
  void queryClient.invalidateQueries({ queryKey: ['document-tables-status', documentId] });
}

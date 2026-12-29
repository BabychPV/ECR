import { useQuery, type QueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { PatchCellsRequest } from '@/api/types';

/*
 * Reading the permit history: apart from `api.ts` / `usePermitHistory.ts` (adding, undoing, splitting), because every document grid
 * reads it and the rest opens with a dialog - the grid chunk is at its budget (`check-bundle-budget.mjs`).
 */

/** Permit history of a document for a period: rows and header fields. */
export type DocumentPermitHistory = components['schemas']['DocumentPermitHistoryDto'];

/**
 * Cache key — under the document prefix (`queryKeys.document.ofDocument`), so any invalidation of the document reaches it.
 */
export function permitHistoryKey(documentId: number, periodKey: number): readonly unknown[] {
  return ['document', documentId, 'permit-history', periodKey];
}

/** `GET /api/v1/documents/{id}/permit-history?periodKey=` — the document's permit history and cells needing a split. */
export function getPermitHistory(documentId: number, periodKey: number): Promise<DocumentPermitHistory> {
  return apiFetch<DocumentPermitHistory>(
    `/api/v1/documents/${String(documentId)}/permit-history?periodKey=${String(periodKey)}`,
  );
}

/**
 * F07: a number saved by hand in place of a calculated one of a month that two permits share: its parts are of the earlier number now. The history
 * is read again at once, so the cell and the Inspector ask to divide it, not only the next check. Any other save asks nothing.
 */
export function refreshDividedNumbers(client: QueryClient, documentId: number, request: PatchCellsRequest): void {
  const key = permitHistoryKey(documentId, request.periodKey);
  const saved = new Map(request.rows.map((row) => [row.rowKey, row.cells]));
  const shared = client.getQueryData<DocumentPermitHistory>(key)?.rows.some((row) =>
    row.splitMonths.some((month) =>
      month.cells.some((cell) => cell.isCalculated === true && saved.get(row.rowKey)?.some((one) => one.columnCode === cell.columnCode) === true),
    ),
  );
  if (shared === true) void client.invalidateQueries({ queryKey: key, exact: true });
}

/**
 * Feature (j) P3: the document's permit history for the period (one request for every grid of the page — same key).
 */
export function usePermitHistory(
  documentId: number,
  periodKey: number,
  enabled = true,
): UseQueryResult<DocumentPermitHistory> {
  return useQuery({
    queryKey: permitHistoryKey(documentId, periodKey),
    queryFn: () => getPermitHistory(documentId, periodKey),
    enabled,
  });
}

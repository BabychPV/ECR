import { apiFetch } from '@/api/client';
import type { CreateRowLocksRequest, RowLockDto } from './api';

/*
 * ✎ rowlock-split (PSS-20 budget): creating locks — a separate module imported only by the lazy dialog
 * (`useCreateRowLocks`), not the grid (`api.ts` is read by the grid, so it lives in its chunk).
 * ⛔ The address — IN FULL next to `apiFetch` (the `EndpointCoverageTests` guard looks for the literal `/api/v1/…`).
 */

/** `POST /api/v1/documents/{id}/row-locks` — locks the table rows (all or nothing). */
export function postRowLocks(documentId: number, body: CreateRowLocksRequest): Promise<RowLockDto[]> {
  return apiFetch<RowLockDto[]>(`/api/v1/documents/${String(documentId)}/row-locks`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}
